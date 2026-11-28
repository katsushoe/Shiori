# ADR 0008: MCP tool usage statistics in shiori.db

## Status

Accepted.

## Context

Until v2.4.2 the server log recorded `search_files` calls and the MCP SDK's
own request lines, but not a uniform history of every tool, and nothing was
kept in a form that could be aggregated. Whether and how Shiori is used by AI
clients could not be answered without parsing logs.

## Decision

- A call-tool request filter (`ToolUsageRecorder.Filter`) wraps every MCP tool
  call. It measures the response time and classifies the outcome as `success`,
  `error` (an exception or `IsError` result) or `cancelled`, together with the
  client name and version from the MCP `initialize` request when available.
- Each call is written to the server log as `[ToolUsage][<tool>] outcome=...
  elapsedMs=... client=...`.
- Each call is also appended to the `tool_usage_events` table of `shiori.db`.
  Rows are queued in memory and saved by a background service in batches, so a
  long index transaction never delays a tool response. A failed save is logged
  as a warning and does not affect the tool call. The queue holds at most 10,000
  rows and drops the oldest when full.
- Tool arguments, such as search text and paths, are not stored.
- The table is created with `CREATE TABLE IF NOT EXISTS` and does not change
  `PRAGMA user_version` (5). Older Shiori versions and the native engine ignore it.
- Statistics are computed on read: `usage_stats` (MCP) and `shiori stats` (CLI)
  return per-tool calls, errors, cancellations and average, nearest-rank 95th
  percentile and maximum response times, optionally for the most recent days.

## Alternatives

- Maintain an aggregate table updated per call: rejected; it cannot answer
  period or percentile questions and duplicates the event data.
- Bump the schema version: rejected; the table is independent of the index and
  a version bump would make older versions refuse the database.
- No retention limit is applied. Rows are about 100 bytes, so even thousands of
  calls a day stay small compared with the file index.
