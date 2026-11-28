use ignore::overrides::OverrideBuilder;
use ignore::{DirEntry, WalkBuilder};
use std::collections::HashSet;
use std::path::Path;
use std::time::UNIX_EPOCH;

pub const DEFAULT_EXCLUSIONS: &[&str] = &[
    ".git",
    "node_modules",
    "bin",
    "obj",
    "target",
    "dist",
    "build",
    ".vs",
    ".idea",
    ".next",
    "coverage",
    "vendor",
    "packages",
];

#[derive(Clone)]
pub struct IndexedFile {
    pub absolute_path: String,
    pub relative_path: String,
    pub file_name: String,
    pub extension: Option<String>,
    pub size: i64,
    pub mtime: i64,
}

pub enum ScanEvent {
    File(IndexedFile),
    DirectoryComplete(String),
}

impl IndexedFile {
    pub fn estimated_bytes(&self) -> usize {
        self.absolute_path.len()
            + self.relative_path.len()
            + self.file_name.len()
            + self.extension.as_ref().map_or(0, String::len)
            + std::mem::size_of::<Self>()
    }
}

pub fn count_directories(root: &Path, exclude_patterns: &[String]) -> Result<u64, String> {
    ensure_root_readable(root)?;
    let mut count = 0_u64;
    for entry in walker(root, exclude_patterns, HashSet::new())?.build() {
        let Some(entry) = accessible_entry(entry)? else {
            continue;
        };
        if entry.file_type().is_some_and(|value| value.is_dir()) {
            count = count.saturating_add(1);
        }
    }
    Ok(count)
}

pub fn scan(
    root: &Path,
    exclude_patterns: &[String],
    completed_directories: &HashSet<String>,
    mut on_event: impl FnMut(ScanEvent) -> Result<(), String>,
) -> Result<(), String> {
    ensure_root_readable(root)?;
    let mut directories = Vec::<(usize, String)>::new();
    for entry in walker(root, exclude_patterns, completed_directories.clone())?.build() {
        let Some(entry) = accessible_entry(entry)? else {
            continue;
        };
        let depth = entry.depth();
        complete_directories(&mut directories, depth, &mut on_event)?;
        let file_type = match entry.file_type() {
            Some(value) => value,
            None => continue,
        };
        if file_type.is_dir() {
            directories.push((depth, relative_path(root, entry.path())?));
            continue;
        }
        if !file_type.is_file() {
            continue;
        }
        let metadata = match entry.metadata() {
            Ok(metadata) => metadata,
            Err(source) if is_skippable(&source) => continue,
            Err(source) => return Err(format!("cannot read file metadata: {source}")),
        };
        let relative_path = relative_path(root, entry.path())?;
        let file_name = entry.file_name().to_string_lossy().into_owned();
        on_event(ScanEvent::File(IndexedFile {
            absolute_path: normalize_path(entry.path()),
            relative_path,
            file_name,
            extension: entry
                .path()
                .extension()
                .and_then(|value| value.to_str())
                .map(str::to_lowercase),
            size: i64::try_from(metadata.len()).unwrap_or(i64::MAX),
            mtime: modified_time(&metadata),
        }))?;
    }
    while let Some((_, path)) = directories.pop() {
        on_event(ScanEvent::DirectoryComplete(path))?;
    }
    Ok(())
}

/// Fails when the workspace root itself cannot be listed, so an unreadable root never
/// publishes an empty index.
fn ensure_root_readable(root: &Path) -> Result<(), String> {
    std::fs::read_dir(root)
        .map(|_| ())
        .map_err(|source| format!("cannot scan workspace: {}: {source}", root.display()))
}

/// Skips entries below the root that the current user may not read, such as
/// `Config.Msi` or service-owned folders on a whole-drive workspace, and entries
/// deleted while a long scan of a live drive was running, such as temporary folders.
fn accessible_entry(entry: Result<DirEntry, ignore::Error>) -> Result<Option<DirEntry>, String> {
    match entry {
        Ok(entry) => Ok(Some(entry)),
        Err(source) if is_skippable(&source) => Ok(None),
        Err(source) => Err(format!("cannot scan workspace: {source}")),
    }
}

fn is_skippable(error: &ignore::Error) -> bool {
    error.io_error().is_some_and(|source| {
        matches!(
            source.kind(),
            std::io::ErrorKind::PermissionDenied | std::io::ErrorKind::NotFound
        )
    })
}

fn complete_directories(
    directories: &mut Vec<(usize, String)>,
    next_depth: usize,
    on_event: &mut impl FnMut(ScanEvent) -> Result<(), String>,
) -> Result<(), String> {
    while directories
        .last()
        .is_some_and(|(depth, _)| *depth >= next_depth)
    {
        let (_, path) = directories.pop().expect("directory stack is not empty");
        on_event(ScanEvent::DirectoryComplete(path))?;
    }
    Ok(())
}

fn walker(
    root: &Path,
    exclude_patterns: &[String],
    completed_directories: HashSet<String>,
) -> Result<WalkBuilder, String> {
    let mut builder = WalkBuilder::new(root);
    let scan_root = root.to_path_buf();
    builder
        .follow_links(false)
        .hidden(false)
        .git_ignore(true)
        .git_global(true)
        .git_exclude(true)
        .require_git(false)
        .parents(true)
        .filter_entry(move |entry| {
            !is_excluded(entry)
                && relative_path(&scan_root, entry.path())
                    .is_ok_and(|path| !completed_directories.contains(&path))
        });

    if !exclude_patterns.is_empty() {
        let mut overrides = OverrideBuilder::new(root);
        for pattern in exclude_patterns {
            overrides
                .add(&format!("!{pattern}"))
                .map_err(|source| format!("invalid exclusion pattern '{pattern}': {source}"))?;
        }
        builder.overrides(
            overrides
                .build()
                .map_err(|source| format!("invalid exclusion patterns: {source}"))?,
        );
    }
    Ok(builder)
}

fn is_excluded(entry: &DirEntry) -> bool {
    entry.depth() > 0
        && DEFAULT_EXCLUSIONS.iter().any(|excluded| {
            entry
                .file_name()
                .to_string_lossy()
                .eq_ignore_ascii_case(excluded)
        })
}

fn relative_path(root: &Path, path: &Path) -> Result<String, String> {
    let relative = path
        .strip_prefix(root)
        .map_err(|source| format!("cannot resolve indexed path: {source}"))?;
    if relative.as_os_str().is_empty() {
        return Ok(".".to_owned());
    }
    Ok(normalize_path(relative))
}

fn modified_time(metadata: &std::fs::Metadata) -> i64 {
    metadata
        .modified()
        .ok()
        .and_then(|value| value.duration_since(UNIX_EPOCH).ok())
        .and_then(|value| i64::try_from(value.as_nanos()).ok())
        .unwrap_or_default()
}

fn normalize_path(path: &Path) -> String {
    path.to_string_lossy().replace('\\', "/")
}

#[cfg(test)]
mod tests {
    use super::{ScanEvent, accessible_entry, count_directories, scan};
    use std::collections::HashSet;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn scan_respects_exclusions_and_reports_directories() {
        let root = temporary_root("scan");
        fs::create_dir_all(root.join("src")).expect("source directory should be created");
        fs::create_dir_all(root.join("target")).expect("excluded directory should be created");
        fs::write(root.join("src").join("main.rs"), "fn main() {}")
            .expect("source file should be written");
        fs::write(root.join("target").join("output.bin"), "ignored")
            .expect("excluded file should be written");

        let count = count_directories(&root, &[]).expect("directories should be counted");
        let mut files = Vec::new();
        let mut directories = Vec::new();
        scan(&root, &[], &HashSet::new(), |event| {
            match event {
                ScanEvent::File(file) => files.push(file.relative_path),
                ScanEvent::DirectoryComplete(path) => directories.push(path),
            }
            Ok(())
        })
        .expect("workspace should be scanned");

        assert_eq!(count, 2);
        assert_eq!(directories.len(), 2);
        assert_eq!(files, ["src/main.rs"]);
        fs::remove_dir_all(root).expect("test directory should be removed");
    }

    #[test]
    fn scan_skips_configured_exclude_patterns() {
        let root = temporary_root("patterns");
        fs::create_dir_all(root.join("generated")).expect("generated directory should be created");
        fs::write(root.join("keep.rs"), "").expect("kept file should be written");
        fs::write(root.join("app.min.js"), "").expect("minified file should be written");
        fs::write(root.join("generated").join("out.rs"), "")
            .expect("generated file should be written");
        let patterns = ["generated/**".to_owned(), "*.min.js".to_owned()];

        let mut files = Vec::new();
        scan(&root, &patterns, &HashSet::new(), |event| {
            if let ScanEvent::File(file) = event {
                files.push(file.relative_path);
            }
            Ok(())
        })
        .expect("workspace should be scanned");

        assert_eq!(files, ["keep.rs"]);
        fs::remove_dir_all(root).expect("test directory should be removed");
    }

    #[test]
    fn denied_and_deleted_entries_are_skipped_and_other_errors_fail() {
        let denied = ignore::Error::WithDepth {
            depth: 1,
            err: Box::new(ignore::Error::WithPath {
                path: "Config.Msi".into(),
                err: Box::new(ignore::Error::Io(std::io::Error::from(
                    std::io::ErrorKind::PermissionDenied,
                ))),
            }),
        };
        let deleted = ignore::Error::Io(std::io::Error::from(std::io::ErrorKind::NotFound));
        let failed = ignore::Error::Io(std::io::Error::other("disk failure"));

        assert!(matches!(accessible_entry(Err(denied)), Ok(None)));
        assert!(matches!(accessible_entry(Err(deleted)), Ok(None)));
        assert!(accessible_entry(Err(failed)).is_err());
    }

    #[test]
    fn missing_root_fails_instead_of_publishing_an_empty_index() {
        let root = temporary_root("missing");

        let error = count_directories(&root, &[]).expect_err("missing root should fail");

        assert!(error.starts_with("cannot scan workspace:"));
    }

    fn temporary_root(label: &str) -> std::path::PathBuf {
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("system time should be valid")
            .as_nanos();
        std::env::temp_dir().join(format!(
            "shiori-index-{label}-{}-{unique}",
            std::process::id()
        ))
    }
}
