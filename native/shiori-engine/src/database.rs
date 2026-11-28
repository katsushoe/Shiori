use crate::index::{self, IndexedFile, ScanEvent};
use rusqlite::{Connection, TransactionBehavior, params};
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::collections::HashSet;
use std::fmt::Write;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const SCHEMA_VERSION: i64 = 5;
const BATCH_FILE_LIMIT: usize = 1_000;
const BATCH_BYTE_LIMIT: usize = 16 * 1024 * 1024;
const BATCH_TIME_LIMIT: Duration = Duration::from_secs(2);

pub struct WorkspaceDatabase {
    connection: Mutex<Connection>,
    info: WorkspaceInfo,
    build_lock_path: PathBuf,
}

/// Message returned when another process is already building the same workspace index.
pub const BUILD_ALREADY_RUNNING: &str = "an index build is already running for this workspace";

/// Path of the file that a running index build keeps locked, shared with the host so it
/// can tell whether a build is running before resuming one.
pub fn build_lock_path(data_root: &Path, workspace_id: &str) -> PathBuf {
    data_root.join("locks").join(format!("index-{workspace_id}.lock"))
}

pub struct WorkspaceInfo {
    pub id: String,
    pub path: String,
    pub name: String,
    pub database_path: String,
    pub schema_version: i64,
}

#[derive(Serialize)]
pub struct IndexStatus {
    pub workspace_id: String,
    pub status: String,
    pub indexed_files: i64,
    pub indexed_directories: Option<i64>,
    pub index_version: i64,
    pub last_scan: Option<String>,
    pub last_full_index: Option<String>,
}

#[derive(Serialize)]
pub struct SqliteDiagnostics {
    pub version: String,
    pub quick_check: String,
}

/// File search conditions; every supplied condition must match, case-insensitively for ASCII.
#[derive(Default)]
pub struct SearchQuery<'a> {
    /// Fragment anywhere in the relative path.
    pub text: Option<&'a str>,
    /// Required start of the file name.
    pub name_prefix: Option<&'a str>,
    /// Required end of the file name.
    pub name_suffix: Option<&'a str>,
}

#[cfg(test)]
impl<'a> SearchQuery<'a> {
    fn text(value: &'a str) -> Self {
        Self {
            text: Some(value),
            ..Self::default()
        }
    }
}

impl WorkspaceDatabase {
    pub fn open_at(root: &Path, data_root: &Path) -> Result<Self, String> {
        let normalized_path = normalize_path(root);
        let workspace_id = workspace_id(&normalized_path);
        std::fs::create_dir_all(data_root)
            .map_err(|source| format!("cannot create data directory: {source}"))?;
        let database_path = data_root.join("shiori.db");
        let mut connection = Connection::open(&database_path)
            .map_err(|source| format!("cannot open workspace database: {source}"))?;
        configure(&connection)?;
        migrate(&mut connection)?;
        let name = root
            .file_name()
            .and_then(|value| value.to_str())
            .unwrap_or(&normalized_path)
            .to_owned();
        register_workspace(&connection, &workspace_id, &normalized_path, &name)?;
        Ok(Self {
            build_lock_path: build_lock_path(data_root, &workspace_id),
            connection: Mutex::new(connection),
            info: WorkspaceInfo {
                id: workspace_id,
                path: normalized_path,
                name,
                database_path: database_path.to_string_lossy().into_owned(),
                schema_version: SCHEMA_VERSION,
            },
        })
    }

    pub fn info(&self) -> &WorkspaceInfo {
        &self.info
    }

    pub fn validate(&self) -> Result<(), String> {
        let connection = self.lock()?;
        let result: String = connection
            .query_row("PRAGMA quick_check", [], |row| row.get(0))
            .map_err(|source| format!("workspace database validation failed: {source}"))?;
        if result != "ok" {
            return Err(format!("workspace database validation failed: {result}"));
        }
        Ok(())
    }

    pub fn build_index(
        &self,
        root: &Path,
        exclude_patterns: &[String],
        total_directories: u64,
        mut progress: impl FnMut(u64, u64, &str),
    ) -> Result<IndexStatus, String> {
        // Held until this function returns; the OS releases it if the process ends.
        let _build_lock = acquire_build_lock(&self.build_lock_path)?;
        let mut connection = self.lock()?;
        let (generation, completed_directory_paths) =
            prepare_index(&mut connection, &self.info.id, total_directories)?;
        let mut batch = Vec::<IndexedFile>::with_capacity(BATCH_FILE_LIMIT);
        let mut batch_bytes = 0_usize;
        let mut last_flush = Instant::now();
        let mut completed_directories = completed_directory_paths.len() as u64;
        let mut last_file_path = None::<String>;

        let scan_result = index::scan(
            root,
            exclude_patterns,
            &completed_directory_paths,
            |event| {
                match event {
                    ScanEvent::File(file) => {
                        progress(
                            completed_directories,
                            total_directories.max(completed_directories),
                            &file.absolute_path,
                        );
                        last_file_path = Some(file.absolute_path.clone());
                        batch_bytes = batch_bytes.saturating_add(file.estimated_bytes());
                        batch.push(file);
                        if batch.len() >= BATCH_FILE_LIMIT
                            || batch_bytes >= BATCH_BYTE_LIMIT
                            || last_flush.elapsed() >= BATCH_TIME_LIMIT
                        {
                            flush_batch(&mut connection, &self.info.id, &generation, &mut batch)?;
                            batch_bytes = 0;
                            last_flush = Instant::now();
                        }
                    }
                    ScanEvent::DirectoryComplete(path) => {
                        checkpoint_directory(
                            &mut connection,
                            &self.info.id,
                            &generation,
                            &path,
                            &mut batch,
                        )?;
                        batch_bytes = 0;
                        last_flush = Instant::now();
                        completed_directories = completed_directories.saturating_add(1);
                    }
                }
                Ok(())
            },
        );
        scan_result?;
        flush_batch(&mut connection, &self.info.id, &generation, &mut batch)?;
        // The pre-count is only a progress estimate: folders created or deleted during a long
        // scan of a live drive change the actual number, and the scanned snapshot is still valid.
        publish_generation(&mut connection, &self.info.id, &generation)?;
        let status = read_index_status(&connection, &self.info.id)?;
        let final_path = last_file_path.unwrap_or_else(|| root.to_string_lossy().into_owned());
        progress(total_directories, total_directories, &final_path);
        Ok(status)
    }

    pub fn index_status(&self) -> Result<IndexStatus, String> {
        let connection = self.lock()?;
        read_index_status(&connection, &self.info.id)
    }

    pub fn search_files(
        &self,
        query: &SearchQuery<'_>,
        limit: usize,
    ) -> Result<Vec<PathBuf>, String> {
        let connection = self.lock()?;
        let text = query.text.map(|value| format!("%{}%", escape_like(value)));
        let name_prefix = query
            .name_prefix
            .map(|value| format!("{}%", escape_like(value)));
        let name_suffix = query
            .name_suffix
            .map(|value| format!("%{}", escape_like(value)));
        let mut statement = connection
            .prepare(
                "SELECT files.relative_path
                 FROM files_v2 AS files
                 JOIN index_state_v2 AS state
                   ON state.workspace_id = files.workspace_id
                  AND state.active_generation = files.generation_id
                 WHERE files.workspace_id = ?1
                   AND (?2 IS NULL OR files.relative_path LIKE ?2 ESCAPE '\\')
                   AND (?3 IS NULL OR files.file_name LIKE ?3 ESCAPE '\\')
                   AND (?4 IS NULL OR files.file_name LIKE ?4 ESCAPE '\\')
                 ORDER BY files.relative_path COLLATE NOCASE
                 LIMIT ?5",
            )
            .map_err(|source| format!("cannot prepare file search: {source}"))?;
        let rows = statement
            .query_map(
                params![self.info.id, text, name_prefix, name_suffix, limit as i64],
                |row| row.get::<_, String>(0),
            )
            .map_err(|source| format!("cannot search file index: {source}"))?;
        rows.map(|row| {
            row.map(PathBuf::from)
                .map_err(|source| format!("cannot read file search result: {source}"))
        })
        .collect()
    }

    fn lock(&self) -> Result<std::sync::MutexGuard<'_, Connection>, String> {
        self.connection
            .lock()
            .map_err(|_| "workspace database lock is poisoned".to_owned())
    }
}

fn flush_batch(
    connection: &mut Connection,
    workspace_id: &str,
    generation: &str,
    batch: &mut Vec<IndexedFile>,
) -> Result<(), String> {
    if batch.is_empty() {
        return Ok(());
    }
    let transaction = connection
        .transaction()
        .map_err(|source| format!("cannot start index batch: {source}"))?;
    {
        let mut statement = transaction
            .prepare_cached(
                "INSERT OR REPLACE INTO files_v2
                 (workspace_id, generation_id, path, relative_path, file_name, extension,
                  size, mtime, indexed_at)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8,
                         strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))",
            )
            .map_err(|source| format!("cannot prepare index batch: {source}"))?;
        for file in batch.iter() {
            statement
                .execute(params![
                    workspace_id,
                    generation,
                    file.absolute_path,
                    file.relative_path,
                    file.file_name,
                    file.extension,
                    file.size,
                    file.mtime
                ])
                .map_err(|source| format!("cannot write index batch: {source}"))?;
        }
    }
    transaction
        .commit()
        .map_err(|source| format!("cannot commit index batch: {source}"))?;
    batch.clear();
    Ok(())
}

fn prepare_index(
    connection: &mut Connection,
    workspace_id: &str,
    total_directories: u64,
) -> Result<(String, HashSet<String>), String> {
    let resumable = connection
        .query_row(
            "SELECT staging_generation, staging_total_directories
             FROM index_state_v2
             WHERE workspace_id = ?1 AND status = 'indexing' AND staging_generation IS NOT NULL",
            params![workspace_id],
            |row| Ok((row.get::<_, String>(0)?, row.get::<_, i64>(1)?)),
        )
        .ok()
        .filter(|(_, total)| *total == total_directories as i64);
    if let Some((generation, _)) = resumable {
        let mut statement = connection
            .prepare(
                "SELECT relative_path FROM index_directory_progress
                 WHERE workspace_id = ?1 AND generation_id = ?2",
            )
            .map_err(|source| format!("cannot prepare index progress: {source}"))?;
        let paths = statement
            .query_map(params![workspace_id, generation], |row| {
                row.get::<_, String>(0)
            })
            .map_err(|source| format!("cannot read index progress: {source}"))?
            .collect::<Result<HashSet<_>, _>>()
            .map_err(|source| format!("cannot read index progress: {source}"))?;
        return Ok((generation, paths));
    }

    cleanup_staging(connection, workspace_id)?;
    let generation = generation_id();
    connection
        .execute(
            "UPDATE index_state_v2
             SET staging_generation = ?2, staging_total_directories = ?3,
                 staging_completed_directories = 0, status = 'indexing'
             WHERE workspace_id = ?1",
            params![workspace_id, generation, total_directories as i64],
        )
        .map_err(|source| format!("cannot initialize index progress: {source}"))?;
    Ok((generation, HashSet::new()))
}

fn checkpoint_directory(
    connection: &mut Connection,
    workspace_id: &str,
    generation: &str,
    relative_path: &str,
    batch: &mut Vec<IndexedFile>,
) -> Result<(), String> {
    flush_batch(connection, workspace_id, generation, batch)?;
    let transaction = connection
        .transaction()
        .map_err(|source| format!("cannot start directory checkpoint: {source}"))?;
    transaction
        .execute(
            "INSERT OR IGNORE INTO index_directory_progress
             (workspace_id, generation_id, relative_path, completed_at)
             VALUES (?1, ?2, ?3, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))",
            params![workspace_id, generation, relative_path],
        )
        .and_then(|_| {
            transaction.execute(
                "UPDATE index_state_v2 SET staging_completed_directories =
                    (SELECT count(*) FROM index_directory_progress
                     WHERE workspace_id = ?1 AND generation_id = ?2)
                 WHERE workspace_id = ?1",
                params![workspace_id, generation],
            )
        })
        .map_err(|source| format!("cannot save directory checkpoint: {source}"))?;
    transaction
        .commit()
        .map_err(|source| format!("cannot commit directory checkpoint: {source}"))
}

fn publish_generation(
    connection: &mut Connection,
    workspace_id: &str,
    generation: &str,
) -> Result<(), String> {
    let transaction = connection
        .transaction()
        .map_err(|source| format!("cannot start index publication: {source}"))?;
    transaction
        .execute(
            "UPDATE index_state_v2 SET active_generation = ?2, status = 'ready',
                 index_version = index_version + 1,
                 indexed_directories =
                    (SELECT count(*) FROM index_directory_progress
                     WHERE workspace_id = ?1 AND generation_id = ?2),
                 last_scan = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
                 last_full_index = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
                 staging_generation = NULL, staging_total_directories = NULL,
                 staging_completed_directories = 0
             WHERE workspace_id = ?1",
            params![workspace_id, generation],
        )
        .and_then(|_| {
            transaction.execute(
                "DELETE FROM index_directory_progress WHERE workspace_id = ?1",
                params![workspace_id],
            )
        })
        .and_then(|_| {
            transaction.execute(
                "DELETE FROM files_v2 WHERE workspace_id = ?1 AND generation_id <> ?2",
                params![workspace_id, generation],
            )
        })
        .and_then(|_| {
            transaction.execute(
                "UPDATE workspaces SET updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
                     last_indexed_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now') WHERE id = ?1",
                params![workspace_id],
            )
        })
        .map_err(|source| format!("cannot publish index: {source}"))?;
    transaction
        .commit()
        .map_err(|source| format!("cannot commit index publication: {source}"))
}

fn cleanup_staging(connection: &mut Connection, workspace_id: &str) -> Result<(), String> {
    let transaction = connection
        .transaction()
        .map_err(|source| format!("cannot start incomplete index cleanup: {source}"))?;
    transaction
        .execute(
            "DELETE FROM files_v2
             WHERE workspace_id = ?1
               AND generation_id <> COALESCE(
                   (SELECT active_generation FROM index_state_v2 WHERE workspace_id = ?1), '')",
            params![workspace_id],
        )
        .and_then(|_| {
            transaction.execute(
                "DELETE FROM index_directory_progress WHERE workspace_id = ?1",
                params![workspace_id],
            )
        })
        .map_err(|source| format!("cannot remove incomplete index data: {source}"))?;
    transaction
        .commit()
        .map_err(|source| format!("cannot commit incomplete index cleanup: {source}"))
}

fn read_index_status(connection: &Connection, workspace_id: &str) -> Result<IndexStatus, String> {
    connection
        .query_row(
            "SELECT state.workspace_id, state.status,
                    (SELECT count(*) FROM files_v2 AS files
                     WHERE files.workspace_id = state.workspace_id
                       AND files.generation_id = state.active_generation),
                    state.indexed_directories, state.index_version,
                    state.last_scan, state.last_full_index
             FROM index_state_v2 AS state WHERE state.workspace_id = ?1",
            params![workspace_id],
            |row| {
                Ok(IndexStatus {
                    workspace_id: row.get(0)?,
                    status: row.get(1)?,
                    indexed_files: row.get(2)?,
                    indexed_directories: row.get(3)?,
                    index_version: row.get(4)?,
                    last_scan: row.get(5)?,
                    last_full_index: row.get(6)?,
                })
            },
        )
        .map_err(|source| format!("cannot read index status: {source}"))
}

pub fn sqlite_diagnostics() -> Result<SqliteDiagnostics, String> {
    let connection = Connection::open_in_memory()
        .map_err(|source| format!("cannot open SQLite diagnostics database: {source}"))?;
    let version = connection
        .query_row("SELECT sqlite_version()", [], |row| row.get(0))
        .map_err(|source| format!("cannot read SQLite version: {source}"))?;
    let quick_check = connection
        .query_row("PRAGMA quick_check", [], |row| row.get(0))
        .map_err(|source| format!("SQLite quick_check failed: {source}"))?;
    Ok(SqliteDiagnostics {
        version,
        quick_check,
    })
}

/// Takes an exclusive lock so two processes, such as the server resuming an interrupted
/// build and a manual or scheduled rebuild, never write the same staging generation.
fn acquire_build_lock(path: &Path) -> Result<std::fs::File, String> {
    if let Some(directory) = path.parent() {
        std::fs::create_dir_all(directory)
            .map_err(|source| format!("cannot create index lock directory: {source}"))?;
    }
    let file = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(path)
        .map_err(|source| format!("cannot open index lock: {source}"))?;
    match file.try_lock() {
        Ok(()) => Ok(file),
        Err(std::fs::TryLockError::WouldBlock) => Err(BUILD_ALREADY_RUNNING.to_owned()),
        Err(std::fs::TryLockError::Error(source)) => {
            Err(format!("cannot lock index build: {source}"))
        }
    }
}

fn configure(connection: &Connection) -> Result<(), String> {
    connection
        .pragma_update(None, "journal_mode", "WAL")
        .and_then(|()| connection.pragma_update(None, "synchronous", "NORMAL"))
        .and_then(|()| connection.pragma_update(None, "foreign_keys", "ON"))
        .and_then(|()| connection.pragma_update(None, "temp_store", "FILE"))
        .and_then(|()| connection.pragma_update(None, "cache_size", -65_536_i64))
        .and_then(|()| connection.pragma_update(None, "mmap_size", 0_i64))
        .map_err(|source| format!("cannot configure workspace database: {source}"))
}

const INDEX_STATE_COLUMNS: [&str; 4] = [
    "staging_generation",
    "staging_total_directories",
    "staging_completed_directories",
    "indexed_directories",
];

/// Reports whether the schema is already current, using only reads so that opening a
/// workspace never waits for the write lock held by a running index build.
fn schema_is_current(connection: &Connection) -> Result<bool, String> {
    let version: i64 = connection
        .pragma_query_value(None, "user_version", |row| row.get(0))
        .map_err(|source| format!("cannot read schema version: {source}"))?;
    if version > SCHEMA_VERSION {
        return Err(format!(
            "workspace database schema {version} is newer than supported {SCHEMA_VERSION}"
        ));
    }
    if version != SCHEMA_VERSION {
        return Ok(false);
    }
    let tables: i64 = connection
        .query_row(
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN
                ('workspaces', 'index_state_v2', 'index_directory_progress', 'files_v2')",
            [],
            |row| row.get(0),
        )
        .map_err(|source| format!("cannot inspect schema: {source}"))?;
    let columns: i64 = connection
        .query_row(
            "SELECT count(*) FROM pragma_table_info('index_state_v2') WHERE name IN (?1, ?2, ?3, ?4)",
            params![
                INDEX_STATE_COLUMNS[0],
                INDEX_STATE_COLUMNS[1],
                INDEX_STATE_COLUMNS[2],
                INDEX_STATE_COLUMNS[3]
            ],
            |row| row.get(0),
        )
        .map_err(|source| format!("cannot inspect index state schema: {source}"))?;
    Ok(tables == 4 && columns == INDEX_STATE_COLUMNS.len() as i64)
}

fn migrate(connection: &mut Connection) -> Result<(), String> {
    if schema_is_current(connection)? {
        return Ok(());
    }
    // Acquire the write lock before reading the schema. A deferred transaction
    // cannot upgrade its read snapshot when another connection is writing.
    let transaction = connection
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .map_err(|source| format!("cannot start schema migration: {source}"))?;
    let current_version: i64 = transaction
        .pragma_query_value(None, "user_version", |row| row.get(0))
        .map_err(|source| format!("cannot read schema version: {source}"))?;
    if current_version > SCHEMA_VERSION {
        return Err(format!(
            "workspace database schema {current_version} is newer than supported {SCHEMA_VERSION}"
        ));
    }
    transaction
        .execute_batch(
            "CREATE TABLE IF NOT EXISTS workspaces (
                id TEXT PRIMARY KEY,
                path TEXT NOT NULL UNIQUE,
                name TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                last_indexed_at TEXT
            );
            CREATE TABLE IF NOT EXISTS index_state_v2 (
                workspace_id TEXT PRIMARY KEY REFERENCES workspaces(id) ON DELETE CASCADE,
                active_generation TEXT,
                index_version INTEGER NOT NULL,
                last_scan TEXT,
                last_full_index TEXT,
                status TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS index_directory_progress (
                workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
                generation_id TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                completed_at TEXT NOT NULL,
                PRIMARY KEY(workspace_id, generation_id, relative_path)
            );
            CREATE TABLE IF NOT EXISTS files_v2 (
                workspace_id TEXT NOT NULL REFERENCES workspaces(id) ON DELETE CASCADE,
                generation_id TEXT NOT NULL,
                path TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                file_name TEXT NOT NULL,
                extension TEXT,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                indexed_at TEXT NOT NULL,
                PRIMARY KEY(workspace_id, generation_id, relative_path)
            );
            CREATE INDEX IF NOT EXISTS files_v2_search
                ON files_v2(workspace_id, generation_id, relative_path COLLATE NOCASE);
            PRAGMA user_version = 5;",
        )
        .map_err(|source| format!("schema migration failed: {source}"))?;
    add_column_if_missing(&transaction, "staging_generation", "TEXT")?;
    add_column_if_missing(&transaction, "staging_total_directories", "INTEGER")?;
    add_column_if_missing(
        &transaction,
        "staging_completed_directories",
        "INTEGER NOT NULL DEFAULT 0",
    )?;
    add_column_if_missing(&transaction, "indexed_directories", "INTEGER")?;
    transaction
        .commit()
        .map_err(|source| format!("cannot commit schema migration: {source}"))
}

fn add_column_if_missing(
    connection: &Connection,
    column: &str,
    definition: &str,
) -> Result<(), String> {
    let exists: i64 = connection
        .query_row(
            "SELECT count(*) FROM pragma_table_info('index_state_v2') WHERE name = ?1",
            params![column],
            |row| row.get(0),
        )
        .map_err(|source| format!("cannot inspect index state schema: {source}"))?;
    if exists == 0 {
        connection
            .execute_batch(&format!(
                "ALTER TABLE index_state_v2 ADD COLUMN {column} {definition};"
            ))
            .map_err(|source| format!("cannot add index state column {column}: {source}"))?;
    }
    Ok(())
}

fn register_workspace(
    connection: &Connection,
    id: &str,
    path: &str,
    name: &str,
) -> Result<(), String> {
    // An unchanged registration is only read, so status and search requests do not
    // wait for the write lock held by a running index build.
    let registered = connection
        .query_row(
            "SELECT count(*) FROM workspaces AS workspace
             JOIN index_state_v2 AS state ON state.workspace_id = workspace.id
             WHERE workspace.id = ?1 AND workspace.path = ?2 AND workspace.name = ?3",
            params![id, path, name],
            |row| row.get::<_, i64>(0),
        )
        .map_err(|source| format!("cannot read workspace registration: {source}"))?;
    if registered == 1 {
        return Ok(());
    }
    connection
        .execute(
            "INSERT INTO workspaces (id, path, name, created_at, updated_at)
             VALUES (?1, ?2, ?3, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
                     strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
             ON CONFLICT(id) DO UPDATE SET path = excluded.path, name = excluded.name,
                 updated_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')",
            params![id, path, name],
        )
        .and_then(|_| {
            connection.execute(
                "INSERT INTO index_state_v2 (workspace_id, index_version, status)
                 VALUES (?1, 0, 'not_indexed') ON CONFLICT(workspace_id) DO NOTHING",
                params![id],
            )
        })
        .map(|_| ())
        .map_err(|source| format!("cannot register workspace: {source}"))
}

fn escape_like(value: &str) -> String {
    value
        .replace('\\', "\\\\")
        .replace('%', "\\%")
        .replace('_', "\\_")
}

fn generation_id() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |value| value.as_nanos());
    format!("{}-{nanos}", std::process::id())
}

fn normalize_path(root: &Path) -> String {
    let mut value = root.to_string_lossy().replace('\\', "/");
    if cfg!(target_os = "windows") {
        if let Some(path) = value.strip_prefix("//?/") {
            value = path.to_owned();
        }
        value.to_lowercase()
    } else {
        value
    }
}

fn workspace_id(normalized_path: &str) -> String {
    Sha256::digest(normalized_path.as_bytes()).iter().fold(
        String::with_capacity(64),
        |mut output, byte| {
            write!(output, "{byte:02x}").expect("writing to String cannot fail");
            output
        },
    )
}

#[cfg(test)]
mod tests {
    use super::{SearchQuery, WorkspaceDatabase, migrate};
    use rusqlite::{Connection, TransactionBehavior};
    use std::fs;
    use std::path::Path;
    use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

    #[test]
    fn migration_waits_for_a_concurrent_writer_on_existing_schema() {
        let root = temporary_root();
        fs::create_dir_all(&root).unwrap();
        let path = root.join("shiori.db");
        let mut connection = Connection::open(&path).unwrap();
        super::configure(&connection).unwrap();
        migrate(&mut connection).unwrap();
        let mut writer = Connection::open(&path).unwrap();
        let write = writer
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .unwrap();
        write
            .execute_batch("CREATE TABLE tool_usage_events (id INTEGER PRIMARY KEY);")
            .unwrap();

        let result = std::thread::scope(|scope| {
            let (ready, started) = std::sync::mpsc::channel();
            let worker = scope.spawn(move || {
                ready.send(()).unwrap();
                migrate(&mut connection)
            });
            started.recv().unwrap();
            std::thread::sleep(std::time::Duration::from_millis(250));
            write.commit().unwrap();
            worker.join().unwrap()
        });
        drop(writer);
        fs::remove_dir_all(root).unwrap();
        result.expect("migration should succeed after the other writer commits");
    }

    #[test]
    fn build_index_fails_while_another_build_holds_the_lock() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(&workspace).expect("workspace should be created");
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");
        let held = super::acquire_build_lock(&database.build_lock_path).expect("lock should be taken");

        let error = database
            .build_index(&workspace, &[], 1, |_, _, _| {})
            .err()
            .expect("a second build should be refused");

        assert_eq!(error, super::BUILD_ALREADY_RUNNING);
        drop(held);
        database
            .build_index(&workspace, &[], 1, |_, _, _| {})
            .expect("the build should run after the lock is released");
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn opening_current_schema_does_not_wait_for_a_writer() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(&workspace).expect("workspace should be created");
        drop(WorkspaceDatabase::open_at(&workspace, &data).expect("database should open"));
        let mut writer = Connection::open(data.join("shiori.db")).unwrap();
        let write = writer
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .unwrap();

        let started = Instant::now();
        let database = WorkspaceDatabase::open_at(&workspace, &data)
            .expect("an up-to-date database should open while another connection writes");

        assert!(started.elapsed() < Duration::from_secs(2));
        drop(write);
        drop(writer);
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn build_index_publishes_when_directory_count_changed_after_counting() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(workspace.join("a").join("b")).expect("workspace should be created");
        fs::write(workspace.join("a").join("b").join("new.txt"), "")
            .expect("file should be written");
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");
        let mut largest_progress = (0, 0);

        // A pre-count of 1 stands for a drive that gained folders while it was scanned.
        let status = database
            .build_index(&workspace, &[], 1, |completed, total, _| {
                assert!(completed <= total, "progress must not exceed 100%");
                largest_progress = largest_progress.max((completed, total));
            })
            .expect("index should publish despite the changed directory count");

        assert_eq!(status.status, "ready");
        assert_eq!(status.indexed_files, 1);
        assert_eq!(status.indexed_directories, Some(3));
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn build_index_streams_metadata_and_publishes_results() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(workspace.join("src")).expect("workspace should be created");
        fs::write(workspace.join("src").join("main.rs"), "fn main() {}")
            .expect("source file should be written");
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");
        let mut progress = Vec::new();

        let status = database
            .build_index(&workspace, &[], 2, |completed, total, path| {
                progress.push((completed, total, path.to_owned()));
            })
            .expect("index should build");
        let results = database
            .search_files(&SearchQuery::text("main"), 20)
            .expect("index should search");

        assert_eq!(status.status, "ready");
        assert_eq!(status.indexed_files, 1);
        assert_eq!(status.indexed_directories, Some(2));
        assert_eq!(progress.len(), 2);
        assert_eq!(progress[0].0, 0);
        assert_eq!(progress[1].0, 2);
        assert!(
            progress
                .iter()
                .all(|(_, _, path)| Path::new(path).is_absolute())
        );
        assert_eq!(results, [std::path::PathBuf::from("src/main.rs")]);
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn search_files_matches_file_name_prefix_and_suffix() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(workspace.join("ThunderbirdPortable"))
            .expect("folder should be created");
        for name in [
            "ThunderbirdPortable.exe",
            "Thunderbird_Setup.msi",
            "readme.txt",
        ] {
            fs::write(workspace.join("ThunderbirdPortable").join(name), "")
                .expect("test file should be written");
        }
        fs::write(workspace.join("thunderbird.log"), "").expect("test file should be written");
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");
        database
            .build_index(&workspace, &[], 2, |_, _, _| {})
            .expect("index should build");
        let search = |query: SearchQuery<'_>| {
            let mut paths = database
                .search_files(&query, 20)
                .expect("index should search")
                .into_iter()
                .map(|path| path.to_string_lossy().into_owned())
                .collect::<Vec<_>>();
            paths.sort();
            paths
        };

        let prefix = search(SearchQuery {
            name_prefix: Some("thunderbird"),
            ..SearchQuery::default()
        });
        let suffix = search(SearchQuery {
            name_suffix: Some(".EXE"),
            ..SearchQuery::default()
        });
        let combined = search(SearchQuery {
            name_prefix: Some("Thunderbird"),
            name_suffix: Some(".msi"),
            ..SearchQuery::default()
        });
        let literal = search(SearchQuery {
            name_prefix: Some("Thunderbird_"),
            ..SearchQuery::default()
        });

        assert_eq!(
            prefix,
            [
                "ThunderbirdPortable/ThunderbirdPortable.exe",
                "ThunderbirdPortable/Thunderbird_Setup.msi",
                "thunderbird.log",
            ]
        );
        assert_eq!(suffix, ["ThunderbirdPortable/ThunderbirdPortable.exe"]);
        assert_eq!(combined, ["ThunderbirdPortable/Thunderbird_Setup.msi"]);
        assert_eq!(literal, ["ThunderbirdPortable/Thunderbird_Setup.msi"]);
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn build_index_more_than_one_batch_publishes_every_file() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(&workspace).expect("workspace should be created");
        for index in 0..1_005 {
            fs::write(workspace.join(format!("file-{index:04}.txt")), [])
                .expect("test file should be written");
        }
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");

        let status = database
            .build_index(&workspace, &[], 1, |_, _, _| {})
            .expect("multi-batch index should build");

        assert_eq!(status.indexed_files, 1_005);
        assert_eq!(status.indexed_directories, Some(1));
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn build_index_resumes_after_completed_directory() {
        let test_root = temporary_root();
        let workspace = test_root.join("workspace");
        let data = test_root.join("data");
        fs::create_dir_all(workspace.join("completed")).expect("completed directory should exist");
        fs::create_dir_all(workspace.join("remaining")).expect("remaining directory should exist");
        fs::write(workspace.join("completed").join("old.txt"), "old")
            .expect("completed file should be written");
        fs::write(workspace.join("remaining").join("new.txt"), "new")
            .expect("remaining file should be written");
        let database = WorkspaceDatabase::open_at(&workspace, &data).expect("database should open");
        {
            let connection = database.connection.lock().expect("database should lock");
            connection
                .execute(
                    "UPDATE index_state_v2 SET status = 'indexing', staging_generation = 'staging',
                         staging_total_directories = 3, staging_completed_directories = 1
                     WHERE workspace_id = ?1",
                    rusqlite::params![database.info.id],
                )
                .expect("staging state should be written");
            connection
                .execute(
                    "INSERT INTO index_directory_progress
                     (workspace_id, generation_id, relative_path, completed_at)
                     VALUES (?1, 'staging', 'completed', 'now')",
                    rusqlite::params![database.info.id],
                )
                .expect("directory checkpoint should be written");
            connection
                .execute(
                    "INSERT INTO files_v2
                     (workspace_id, generation_id, path, relative_path, file_name, extension,
                      size, mtime, indexed_at)
                     VALUES (?1, 'staging', ?2, 'completed/old.txt', 'old.txt', 'txt', 3, 0, 'now')",
                    rusqlite::params![
                        database.info.id,
                        workspace.join("completed").join("old.txt").to_string_lossy()
                    ],
                )
                .expect("staged file should be written");
        }
        let mut progress = Vec::new();

        let status = database
            .build_index(&workspace, &[], 3, |completed, _, path| {
                progress.push((completed, path.to_owned()));
            })
            .expect("index should resume");
        let results = database
            .search_files(&SearchQuery::text(".txt"), 20)
            .expect("index should search");

        assert_eq!(status.indexed_files, 2);
        assert_eq!(status.indexed_directories, Some(3));
        assert_eq!(progress.len(), 2);
        assert_eq!(progress[0].0, 1);
        assert_eq!(progress[1].0, 3);
        assert!(
            progress
                .iter()
                .all(|(_, path)| Path::new(path).is_absolute())
        );
        assert_eq!(results.len(), 2);
        {
            let connection = database.connection.lock().expect("database should lock");
            let checkpoints: i64 = connection
                .query_row("SELECT count(*) FROM index_directory_progress", [], |row| {
                    row.get(0)
                })
                .expect("checkpoint count should be readable");
            let staging_generation: Option<String> = connection
                .query_row(
                    "SELECT staging_generation FROM index_state_v2 WHERE workspace_id = ?1",
                    rusqlite::params![database.info.id],
                    |row| row.get(0),
                )
                .expect("staging state should be readable");
            assert_eq!(checkpoints, 0);
            assert_eq!(staging_generation, None);
        }
        drop(database);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    #[test]
    fn unified_database_isolates_workspace_indexes() {
        let test_root = temporary_root();
        let first_workspace = test_root.join("first");
        let second_workspace = test_root.join("second");
        let data = test_root.join("data");
        fs::create_dir_all(&first_workspace).expect("first workspace should be created");
        fs::create_dir_all(&second_workspace).expect("second workspace should be created");
        fs::write(first_workspace.join("first.txt"), []).expect("first file should be written");
        fs::write(second_workspace.join("second.txt"), []).expect("second file should be written");
        let first = WorkspaceDatabase::open_at(&first_workspace, &data)
            .expect("first database should open");
        let second = WorkspaceDatabase::open_at(&second_workspace, &data)
            .expect("second database should open");

        first
            .build_index(&first_workspace, &[], 1, |_, _, _| {})
            .expect("first index should build");
        second
            .build_index(&second_workspace, &[], 1, |_, _, _| {})
            .expect("second index should build");

        assert_eq!(first.info().database_path, second.info().database_path);
        assert_eq!(
            first
                .search_files(&SearchQuery::text("first"), 20)
                .expect("first search should work")
                .len(),
            1
        );
        assert!(
            first
                .search_files(&SearchQuery::text("second"), 20)
                .expect("isolated search should work")
                .is_empty()
        );
        assert_eq!(
            second
                .search_files(&SearchQuery::text("second"), 20)
                .expect("second search should work")
                .len(),
            1
        );
        drop(first);
        drop(second);
        fs::remove_dir_all(test_root).expect("test directory should be removed");
    }

    fn temporary_root() -> std::path::PathBuf {
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("system time should be valid")
            .as_nanos();
        std::env::temp_dir().join(format!("shiori-db-test-{}-{unique}", std::process::id()))
    }
}
