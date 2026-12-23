# sshjobs

**MCP server, CLI and dashboard for long-running SSH jobs.**

<!-- mcp-name: io.github.usikpavel/sshjobs -->

[![nuget](https://img.shields.io/nuget/v/SshJobs)](https://www.nuget.org/packages/SshJobs)
![OS](https://img.shields.io/badge/OS-Windows%20%7C%20Linux%20%7C%20macOS-blue)
[![license](https://img.shields.io/badge/license-MIT-green)](https://github.com/usikpavel/sshjobs/blob/v0.1.4/LICENSE)

**English** | [Русский](https://github.com/usikpavel/sshjobs/blob/v0.1.4/README.ru.md)

`sshjobs` runs long commands on remote machines over SSH and keeps them alive after the connection drops:
builds, deploys, backups, log tailing. It is a .NET tool with three faces:

- **MCP server** — an AI agent starts a job, reads its log, greps it, waits for a line, kills it;
- **CLI** — the same operations from a terminal, including one-shot `exec`;
- **dashboard** — a local page with the job list and a live log tail.

[![sshjobs dashboard](https://raw.githubusercontent.com/usikpavel/sshjobs/v0.1.4/assets/sshjobs-ui.png)](https://raw.githubusercontent.com/usikpavel/sshjobs/v0.1.4/assets/sshjobs-ui.png)

> **Status: 0.1.4.** Command names and MCP tool names may change before 1.0.

> **Used by [Solo .NET Harness](https://github.com/usikpavel/solo-dotnet-harness); the harness starts the service from a VS Code task and gives the agent the `sshjobs` MCP server.**

## What is sshjobs?

sshjobs turns a long SSH command into a job with an id, a state, an exit code and a log on the target
machine.

An SSH session dies with your terminal. A build that takes twenty minutes dies with it, and the next
attempt starts from zero. `nohup` keeps the process but not the result: you still need to find the log,
remember the host, and copy the exit code by hand.

The bigger problem is the agent. An AI assistant works in steps and loses the terminal between them.
`ssh_exec` that blocks for twenty minutes is useless; an interactive session cannot be resumed by the
next tool call.

`sshjobs` separates the job from the connection:

- the command runs under `setsid` (Linux) or WMI (Windows) and survives the SSH session;
- every job has an id, a state, an exit code and a log file on the target machine;
- starting, reading, waiting and killing are separate calls, so an agent or a script can reconnect at
  any time;
- the same job is visible in the CLI, in MCP and on the dashboard.

## Key Features

- **Long commands stop being scary.** A deploy or a test suite runs as a job; you close the laptop and
  read the tail later.
- **The agent stops polling a blocked call.** `ssh_start` returns at once, `ssh_wait` waits for a
  regexp or a timeout, `ssh_tail` returns new bytes from an offset.
- **One place for every host.** `hosts.json` lists Linux and Windows machines; the platform decides
  how commands are wrapped, the MCP tool names stay the same.
- **The log is on the machine, not in the terminal buffer.** `ssh_grep` and `ssh_head` search the
  remote log, so a multi-megabyte output never travels over the wire in full.
- **Jobs outlive the agent chat.** The state directory is shared by every user listed in `hosts.json`,
  so a job started by one account is visible to another.

## Examples

```bash
sshjobs                      # start the service: MCP endpoint and dashboard
sshjobs exec --host build "systemctl status nginx"
# from an agent or MCP client:
# ssh_start → ssh_status / ssh_tail → ssh_wait → ssh_kill
```

## When not to use it

One-off commands that finish in a second (plain `ssh` is simpler), a fleet of dozens of machines with
orchestration and inventory (use a configuration-management tool), or hosts where you cannot get a
non-interactive shell and a writable state directory.

## Requirements

- .NET 10 SDK or the ASP.NET Core runtime on Windows, Linux or macOS. The dashboard uses the ASP.NET
  Core shared framework; the SDK includes it.
- SSH access to the target hosts (Linux or Windows) with key-based authentication. Password login is
  not supported; a sudo password, if needed, is read from a file.
- A writable state directory on every host: `/var/tmp/sshjobs` on Linux, `C:\ProgramData\sshjobs` on
  Windows.
- `setsid` on Linux (normally present) and PowerShell 5.1+ on Windows.
- A `hosts.json` with at least one host; the tool does not create it.

## Installation

Global tool (recommended for a workstation):

```bash
dotnet tool install -g SshJobs
sshjobs --version
```

Local tool inside a repository:

```bash
dotnet new tool-manifest
dotnet tool install SshJobs
dotnet tool run sshjobs --version
```

## Configuration

Create `~/.sshjobs/hosts.json` (or pass `--config`, or set `SSHJOBS_CONFIG`):

```json
{
  "projectName": "home-lab",
  "defaultHost": "build",
  "remoteStateDir": "/var/tmp/sshjobs",
  "maxOutputBytes": 32768,
  "retentionHours": 24,
  "trustFile": "known_hosts",
  "hostKeyPolicy": "tofu",
  "hosts": {
    "build": {
      "host": "build.example.com",
      "port": 22,
      "user": "deploy",
      "keyFile": "keys/id_ed25519",
      "platform": "linux"
    },
    "winbox": {
      "host": "192.0.2.10",
      "user": "admin",
      "keyFile": "keys/id_rsa",
      "knownHostsFile": "known_hosts",
      "platform": "windows"
    }
  }
}
```

**One rule for paths:** every relative path in `hosts.json` (`keyFile`, `trustFile`, `knownHostsFile`,
`passphraseFile`, `sudoPasswordFile`) is resolved from the directory of `hosts.json`, not from the
current directory. Absolute paths are used as is.

The config is searched in this order: `--config <path>`, `SSHJOBS_CONFIG`, `~/.sshjobs/hosts.json`.

| Field | Default | Meaning |
|---|---|---|
| `projectName` | directory name | Title shown on the dashboard; empty means the config directory name |
| `defaultHost` | — | Host used when a tool call does not name one |
| `remoteStateDir` | `/var/tmp/sshjobs` | Job state directory on Linux hosts (mode `2770`, shared by host users) |
| `maxOutputBytes` | `32768` | How many bytes an MCP tool returns for one call |
| `retentionHours` | `24` | Finished jobs older than this are cleaned up (`0` — never) |
| `cleanupIntervalMinutes` | `2` | How often the background cleanup runs |
| `logMaxBytes` | `8388608` | Log is trimmed to head and tail above this size (`0` — no limit) |
| `logCollapseCr` | `true` | Collapse `\r` redraws in the log while writing, like a terminal |
| `trustFile` | `known_hosts` | File this tool may append host keys to |
| `hostKeyPolicy` | `tofu` | `knownHosts` (reject unknown), `tofu` (remember), `insecure` |
| `hosts` | — | `name → host` map |

A host entry: `host`, `port` (22), `user`, `keyFile` (private key), `askpassCommand` (prints the key
passphrase to stdout; it is a Windows command — on Linux and macOS use `passphraseFile`),
`passphraseFile`, `knownHostsFile`, `sudoPasswordFile`, `platform` (`linux` or `windows`), `stateDir`
(overrides `remoteStateDir` for this host).

## Run

```bash
sshjobs
```

The process is the service: MCP endpoint at `http://127.0.0.1:9179/mcp`, dashboard at
`http://127.0.0.1:9179/`. It listens on loopback only. Options: `--port` / `SSHJOBS_PORT`,
`--config`, `--exit-with <pid>` (stop with a parent process), `--mcp-config <path>` (self-nudge file).

MCP client entry:

```json
{
  "mcpServers": {
    "sshjobs": { "url": "http://127.0.0.1:9179/mcp" }
  }
}
```

## Diagnostics

The server logs MCP requests and connection lifecycle to the console and, when `SSHJOBS_LOG` is set, to that file:

- `MCP -> ... [trace] from <remote>` / `MCP <- ...` — every request with its connection trace id and remote endpoint; `initialize` also shows the client name, version and protocol.
- `MCP xx ...` — a request aborted by the client (disconnect, sleep, timeout) with the exception or disconnect reason.
- `MCP !! ...` — an unhandled exception while processing a request.
- `MCP conn ...` (`SshJobs.McpConnections`) — a connection closed without any request after a timeout (5 s), with an aborted request, or with a transport exception. Normal connections and short unused connections are logged at `Debug` only.

Set `SSHJOBS_LOG_LEVEL=Debug` to log every connection open/close and Kestrel connection events (FIN/reset). The default level is `Information`; this keeps the log compact while preserving the events needed to explain a dropped session.

## MCP tools

| Tool | What it does |
|---|---|
| `ssh_exec` | Run a command and wait for it (bounded by a timeout); returns output and exit code |
| `ssh_start` | Start a job, return its id at once |
| `ssh_status` | State, exit code, pid, log size of a job |
| `ssh_tail` | New log bytes from an offset |
| `ssh_head` | First lines of the log |
| `ssh_grep` | Search the remote log with a regexp |
| `ssh_wait` | Wait for the job to finish or for a regexp to appear |
| `ssh_kill` | Kill a running job |
| `ssh_cleanup` | Remove finished jobs older than N hours |
| `ssh_jobs` | List jobs with brief statuses |
| `ssh_hosts` | List hosts from `hosts.json` and the default host |

The job backend follows the host platform. On Linux the command runs through `bash -lc` under `setsid`;
on Windows through PowerShell, started with WMI so it is not a child of `sshd`. Before a Windows job
is created, the command is parsed by PowerShell: a syntax error is returned at once with the line and
column, and no job appears. Job files live in `/var/tmp/sshjobs` or `C:\ProgramData\sshjobs`; the
format is the same, so the tool name and the result shape do not depend on the platform.

## Dashboard

The dashboard shows jobs from the state directory: state, exit code, size, start time, live log tail.
Texts are English by default; the button switches to Russian and remembers the choice in
`localStorage`. Rows can be marked and deleted; cleanup uses `retentionHours`.

## CLI

```bash
sshjobs exec --host build "systemctl status nginx"
sshjobs selftest        # connection, basic commands
sshjobs selftest-jobs   # start → status → tail → grep → wait → kill
sshjobs selftest-logcap # log trimming
sshjobs selftest-cr     # carriage-return collapsing
```

`exec` is for scripts and emergencies; MCP tools are the main path for agents.

## Security

- The server binds `127.0.0.1`; there is no authentication and none is needed for a loopback-only
  service. Do not expose the port to a network.
- Keys, `known_hosts`, `hosts.json` and logs stay on your machine and on the target hosts. This
  repository contains no hosts, keys or passwords.
- Host keys are checked against `trustFile` and `knownHostsFile`. `tofu` remembers the first key it
  sees; switch to `knownHosts` when the list is stable.
- Sudo passwords are read from a file named in `hosts.json` and are passed to `sudo -S`, not kept in
  the process arguments.

## Build and test

```bash
dotnet build sshjobs.slnx
dotnet run --project tests/SshJobs.Tests/SshJobs.Tests.csproj
dotnet pack src/SshJobs/SshJobs.csproj -c Release -o nupkg
```

The test project uses TUnit (`Microsoft Testing Platform`). The package contains
`tools/net10.0/any/sshjobs.dll`, `wwwroot/**` (dashboard and dictionaries) and `.mcp/server.json`.

## Update and uninstall

```bash
dotnet tool update -g SshJobs
dotnet tool uninstall -g SshJobs
```

After updating a running service, restart it: the process keeps the old version.

## License

MIT. See [LICENSE](https://github.com/usikpavel/sshjobs/blob/v0.1.4/LICENSE).
