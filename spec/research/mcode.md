# MiniMax Code (`mcode`) — Research Notes

Observed on macOS with `@minimax-ai/code` 0.8.0 (`/Users/.../.minimax-code/bin/mcode`) and `@minimax-ai/code-acp` 0.8.1
(T3 Code ACP launcher) on 2026-12-02.

## Data directory & storage layout

From `chunk-3KHZ6DJQ.js` and `chunk-NYWJFN2K.js`:
- Root resolution: `$MINIMAX_DATA_DIR` (trimmed when non-blank), else `$MAVIS_DATA_DIR` (trimmed when non-blank), else
  `~/.minimax` (`os.homedir()` + `.minimax`: `$HOME/.minimax` on macOS/Linux, `%USERPROFILE%\.minimax` on Windows).
- Active v2 SQLite database: `<dataDir>/v2/sqlite/runtime-state.sqlite` (WAL journal mode).
- Per-session transcript folders also exist under `<dataDir>/v2/sessions/YYYY/MM/DD/<HH-MM-SS-mmm>-session_<base64>/`
  with `manifest.json`, `llm-call.json`, and `messages.jsonl`.
  - In `messages.jsonl`, `message.timestamp` is the request start time (pi-agent runtime), with no completion time or
    duration field.
  - In `runtime-state.sqlite`, `local_runtime_message_rows` stores each persisted message with `id` (monotonic
    autoincrement), `session_id`, `msg_id` (UUID), `role` (`user` | `assistant` | `NULL`), `created_at_ms` (epoch ms),
    and `data_json`.
  - For completed `assistant` rows (2,437 / 2,449 rows observed across 22 non-empty sessions; the remaining 12 are
    aborted/error rows with no `usage`), `data_json` carries:
    - `usage`: `{input_tokens, output_tokens, cache_read, total_tokens, context_window, request_duration_ms,
      decode_duration_ms}` (and `cache_write` when present). `input_tokens` excludes `cache_read` (`input_tokens +
      cache_read + output_tokens == total_tokens`).
    - `request_duration_ms`: end-to-end model request duration from request send to completion (excluding tool
      execution).
    - `decode_duration_ms`: time from first streamed token to completion (`now() - firstTokenMs`). In ~1.1% of rows
      `decode_duration_ms >= request_duration_ms` due to separate clock reads; `firstMs` is emitted only when
      `0 <= decode_duration_ms < request_duration_ms`.
    - `context_usage_telemetry.model`: model id (observed: `MiniMax-M3.1-Flash`, `MiniMax-M3.1-Flash-Preview`).
    - `canonical_message_id`: stable id matching `messages.jsonl` `message_id`, preserved across forked/copied rows.
    - `finish_reason`: `"toolUse"`, `"stop"`, `"aborted"`, or `null`.
- `local_runtime_sessions` stores `session_id`, `workspace_dir`, `project_workspace_dir`, `parent_session_id` (non-empty
  for sub-agents; 2 observed), `created_at_ms`, `updated_at_ms`.

## Process identity

- Wrapper binary: `~/.minimax-code/bin/mcode` → `~/.minimax-code/releases/<ver>/.mcode-launcher` → Node running
  `.../lib/node_modules/@minimax-ai/code/cli.js`.
- Process title in JS: `process.title = "minimax-code"`.
- ACP server: `mcode acp` or Node running `@minimax-ai/code-acp/acp.js`.

## Quota (OAuth Coding Plan)

From `chunk-BLRAU5OB.js` and `chunk-M5KIXQSF.js`:
- OAuth credentials are stored at `<dataDir>/auth/prod/<region>/mcode-public/auth.json` (`region` is `cn` or `en`),
  with metadata in `auth-state.json`.
  - `auth.json` has `{"schemaVersion": 1, "records": {"<key>": {"accessToken": "...", "refreshToken": "...",
    "expiresAtMs": 1796131997985, ...}}}`.
  - `refreshToken` is never read or refreshed by Agent Speed (QUOTAS 9.1).
- Hosts by region (`prod`):
  - `cn`: agent host `https://agent.minimaxi.com`, open-platform host `https://www.minimaxi.com`
  - `en`: agent host `https://agent.minimax.io`, open-platform host `https://platform.minimax.io`
- Billing context lookup (cached for the access token's lifetime):
  1. `GET <agentHost>/v1/api/user/info?<query>` → `data.userInfo.realUserID` (or `real_user_id`).
  2. `POST <agentHost>/matrix/api/v1/user/get_user_extra_info?<query>` (body `{}`) → first entry of `data.workspaces`
     with `workspace_type == 0` gives `op_group_id` and `has_token_plan`.
  - Both Matrix endpoints require headers `User-Agent: MiniMaxCode`, `Authorization: Bearer <accessToken>`,
    `x-timestamp: <unixSeconds>`, `x-signature: md5("<unixSeconds>I*7Cf%WZ#S&%1RlZJ&C2<body>")`, and
    `yy: md5("<encodeURIComponent(pathAndQuery)>_<bodyOrEmptyObj><md5(unixMs)>ooui")`.
- Quota endpoint:
  - `GET <openPlatformHost>/v1/api/openplatform/coding_plan/remains?business=Agent&device_platform=mcode` with
    `Accept: application/json`, `Authorization: Bearer <accessToken>`, and `X-Group-Id: <opGroupId>`.
  - Response: `base_resp.status_code == 0` (when numeric); `model_remains[0]` carries:
    - 5-hour window (`interval`): `current_interval_status == 3` means unlimited (no window); remaining % is
      `current_interval_remaining_percent` else `current_interval_usage_count / current_interval_total_count * 100`;
      `usedPercent = 100 - clamp(remaining, 0, 100)`; reset at `end_time` (epoch ms > 0).
    - Weekly window (`weekly`): `current_weekly_status == 3` means unlimited (no window); remaining % is
      `current_weekly_remaining_percent` else `current_weekly_usage_count / current_weekly_total_count * 100`;
      `usedPercent = 100 - clamp(remaining, 0, 100)`; reset at `weekly_end_time` (epoch ms > 0).
