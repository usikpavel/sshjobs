# Changelog

## 0.1.5 — 2026-12-24

- Fixed `KeepAliveTimeout`: `TimeSpan.MaxValue` overflowed Kestrel's timer on .NET 10 and closed
  idle connections after ~0.5 s, so a client reusing a pooled keep-alive socket got `fetch failed`
  (the 23.12.2026 incident). Use a finite 24 h timeout instead.
- Regression test: an idle TCP connection stays open longer than 1 s.

## 0.1.4 — 2026-12-23

- A connection closed without any HTTP request is logged at Warning only when it lived long enough
  to be a possible timeout (5 s); short unused connections (browser preconnect for the dashboard)
  stay at Debug, so the log is not flooded.

## 0.1.3 — 2026-12-23

- Connection logs resolve the remote endpoint from the Kestrel socket feature on .NET 10 (the
  endpoint feature is not present at the transport-middleware layer), so `MCP ->` and `MCP conn`
  show the real IPv4/IPv6 address and port.
- HTTP requests are counted on a connection for every path (`/health`, dashboard, `/mcp`): only a
  connection with no HTTP request at all is reported as "closed without a request".

## 0.1.2 — 2026-12-23

- MCP connection diagnostics: every request line now shows the remote endpoint, and `initialize`
  also logs the client name, version and protocol.
- A connection closed without any request, with an aborted request or with a transport exception is
  logged at Warning with the connection id, remote endpoint, duration and reason; normal connections
  are logged at Debug only.
- `SSHJOBS_LOG_LEVEL` sets the `SshJobs` log level (`Information` by default); `Debug` adds every
  connection open/close and Kestrel connection events.

## 0.1.1 — 2026-12-18

- Windows: the command is checked with the PowerShell parser before the job is created. A syntax error
  makes `ssh_start` and `ssh_exec` return an error with the line and column at once, without a job
  directory or a WMI process.
- macOS is listed on the OS badge and tested in CI; `askpassCommand` is documented as a Windows command
  (use `passphraseFile` on Linux and macOS).

## 0.1.0 — 2026-12-16

- First public release: MCP server, CLI and dashboard for long-running SSH jobs.
- Windows commands with double quotes run verbatim: the script is passed to PowerShell through stdin in
  base64, not embedded in the command line.
- `ssh_wait` with `until` waits for a real match: an empty `grep` result is no longer treated as a match,
  and `ssh_grep` returns `(no matches)` when the log has none.
- Jobs survive the SSH session: `setsid` on Linux, WMI on Windows; state in `/var/tmp/sshjobs` or
  `C:\ProgramData\sshjobs`.
- MCP tools: `ssh_exec`, `ssh_start`, `ssh_status`, `ssh_tail`, `ssh_head`, `ssh_grep`, `ssh_wait`,
  `ssh_kill`, `ssh_cleanup`, `ssh_jobs`, `ssh_hosts`.
- Dashboard: English by default, Russian switchable; live log tail; marked-row delete.
- Extracted from the usikpavel.ru project. Relative paths in `hosts.json` resolve from the config
  directory; the config defaults to `~/.sshjobs/hosts.json`.
