# Changelog

## 0.1.0 — 2026-12-16

- First public release: MCP server, CLI and dashboard for long-running SSH jobs.
- Jobs survive the SSH session: `setsid` on Linux, WMI on Windows; state in `/var/tmp/sshjobs` or
  `C:\ProgramData\sshjobs`.
- MCP tools: `ssh_exec`, `ssh_start`, `ssh_status`, `ssh_tail`, `ssh_head`, `ssh_grep`, `ssh_wait`,
  `ssh_kill`, `ssh_cleanup`, `ssh_jobs`, `ssh_hosts`.
- Dashboard: English by default, Russian switchable; live log tail; marked-row delete.
- Extracted from the usikpavel.ru project. Relative paths in `hosts.json` resolve from the config
  directory; the config defaults to `~/.sshjobs/hosts.json`.
