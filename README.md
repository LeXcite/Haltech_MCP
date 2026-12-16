# haltech-read — read-only MCP server for Haltech Elite ECUs

An AI-facing, **read-only** window onto a Haltech Elite ECU (verified on
Elite 1500, fw 3.13.4) over the reverse-engineered Haltech NSP USB-cable
protocol. Point OpenCode / Claude / Codex at it and the model reads exactly
what Haltech NSP shows — live channels, fuel & ignition maps, DTCs, the
settings catalog — while a human keeps doing the tuning in NSP.

**No write path exists anywhere in the stack.** The server advises and
verifies; edits happen by hand in Haltech NSP.

## What is in the box

| Piece | Role |
| --- | --- |
| `src/HaltechRead.Mcp` | the product: headless stdio MCP exe, 10 read-only tools + strip-chart logger |
| `src/HaltechRead.Protocol` | NSP framing, CRC, session, identity blob |
| `src/HaltechRead.Core` | catalog model, value decoding, unit scales, snapshot, logger stats/events |
| `src/HaltechRead.Transport` | links: FTDI D2XX, VCP COM, replay (offline dumps), simulate (animated fake ECU) |
| `src/HaltechRead.Tests` | 44 tests, all green without a cable |
| `tools/extract_nsp_catalog.py` | regenerates the settings catalog from the proprietary NSP `.hdef` |
| `re/cache/elite1500_3_13_4.json` | the settings catalog itself — 3,181 live channels, 1,596 tables (ships with the repo) |
| `re/nspx/` | offline `.hdef` decryptor used to regenerate the catalog (build once; needs NSP) |
| `skills/Haltech_MCP/` | companion skill for AI clients (tool map, semantics, recipes) |
| `docs/protocol/` | RE notes: transport, data model, hardware visit log, MCP server |

## Prerequisites

- **Haltech NSP installed on the same PC** — the vendor software. It is the
  source of the settings catalog (the `.hdef` definition files under
  `C:\ProgramData\Haltech\Nexus\Definitions\`), it brings the USB-cable
  driver, and NSP stays where tuning edits happen by hand. The server itself
  never needs NSP *running*: the catalog ships with the repo, and only
  regeneration (Settings catalog section) needs an NSP-equipped machine.
- **.NET 9 SDK** — only to build from source; the self-contained release
  runs without it.
- **The Haltech USB cable** (FTDI). D2XX enumeration is broken on the real
  cable — use the VCP COM port; `--list` shows what the machine has.

## Install (summary)

```powershell
# 1. build (self-contained win-x64; the published exe runs without the SDK):
dotnet publish src\HaltechRead.Mcp -c Release -r win-x64 --self-contained
# -> src\HaltechRead.Mcp\bin\Release\net9.0\win-x64\publish\HaltechRead.Mcp.exe

# 2. config (optional): copy haltech.config.example.json next to the exe
#    as haltech.config.json — CLI flags win over the file.
#    (The settings catalog ships with the repo — no generation step.)

# 3. smoke checks (no car needed):
dotnet run --project src\HaltechRead.Mcp -- --list
dotnet run --project src\HaltechRead.Mcp -- --selftest
```

Then wire an AI client (next section) and install the `Haltech_MCP` skill
into the client's skills folder.

## Running

Against the car: `HaltechRead.Mcp.exe --transport vcp`. The COM port need
not be pinned — every PC enumerates a different one — so with no `--com`
the first hardware call probes the attached ports and the ECU's identity
answer picks the right cable (the winner is cached for the process;
`--list` shows the environment, `--com COMn` pins it when you know it).
VCP works and the wire protocol is identical to D2XX. No flags = stdio MCP
server: the AI client spawns the exe and talks JSON-RPC over its
stdin/stdout.

The process lives with the client and dies with it: OpenCode starts it when a
project opens, kills it when the last one closes, and an idle server is just
one blocked stdin read — no polling, no service. The COM port is opened by
the first ECU call; once open, it is handed back to NSP automatically after
60 idle seconds (`--idle-release`, 0 = never) while the snapshot keeps
answering from RAM — the next cable read reconnects on its own.

## Commands (CLI)

| Command | What it does |
| --- | --- |
| *(no flags)* | stdio MCP server — the client spawns it and talks JSON-RPC |
| `--list` | attached FTDI devices / COM ports, exit |
| `--selftest` | exercise the tool dispatcher without an ECU |
| `--print-tools` | dump the 10 tool schemas, exit |
| `--dump [dir]` | hardware session: handshake + full region dumps + timings (default `<logs>\hw-<timestamp>`, or `[dir]`) |
| `--transport d2xx\|vcp\|replay\|simulate` | pick the link (simulate = animated fake ECU) |
| `--com <COMn>` / `--serial <s>` | pin the VCP port / D2XX device (optional — unpinned, the first hardware call finds the Haltech and caches it) |
| `--replay-dir <dir>` | folder of `dump_cmdNN.bin` fixtures for the replay transport |
| `--catalog <json>` / `--logs <dir>` | catalog path / raw-traffic log directory |
| `--stale <sec>` | snapshot age threshold for the status auto-refresh note |
| `--idle-release <sec>` | close the cable handle after this many idle seconds (NSP takes the port; the next read reconnects); 0 = never (default 60) |
| `--target <byte>` | frame target byte (verified 0x00 at the session) |
| `--config <json>` | file form of all of the above (flags win over the file) |

## Wiring an AI client

The server runs on the **same PC as the cable and the AI client**: OpenCode
spawns `HaltechRead.Mcp.exe` itself and talks MCP over stdio (newline-
delimited JSON-RPC). The server lives and dies with the client session; one
process owns the cable:

```sh
# OpenCode (the client spawns and manages the server; --com/--serial are
# optional pins — unpinned, the first hardware call finds the Haltech):
opencode mcp add haltech --global -- "<repo>\src\HaltechRead.Mcp\bin\Release\net9.0\win-x64\publish\HaltechRead.Mcp.exe" --transport vcp
```

Codex / Claude Code / any stdio client: `docs/mcp-clients.txt`. The
companion skill `Haltech_MCP` goes into the client's skills folder (install
table inside `skills/Haltech_MCP/SKILL.md`; the skill id is the directory
name).

Within a session, `cable release` / `cable connect` hand the port to
Haltech NSP and take it back without restarting the server.

## Tools (all read-only)

`status` · `refresh` · `channels` · `live` · `maps` · `params` · `dtcs` ·
`log` · `cable` (release/connect the port for NSP) · `logger` (strip-chart
recorder: CSV + stats + below/above/rising event rules).

Agent order of work: `status` → `refresh` → `live`/`maps`/…; every read after
a refresh is served from RAM without touching the bus.

## Settings catalog

`re/cache/elite1500_3_13_4.json` ships with the repo (~9 MB): 19,312 catalog
records for Elite 1500 fw 3.13.4 — 3,181 live channels, 1,596 tables, 228
unit scales. It is extracted from the proprietary NSP `.hdef` with the
`re/nspx` helper (whose sources ship too), so a fresh clone sees every
sensor right after the build — no catalog generation step needed.

Regenerate when the firmware/definition changes (one NSP-equipped machine):

```powershell
dotnet build re\nspx -c Release   # once; the helper loads NSP.dll at runtime
python tools\extract_nsp_catalog.py --hdef "C:\ProgramData\Haltech\Nexus\Definitions\Elite1500_3.13.4 - Release.hdef" --out re\cache\elite1500_3_13_4.json
```

## Config

`haltech.config.example.json` — copy next to the exe as `haltech.config.json`
(or `--config <path>`; CLI flags win over the file). Transport, serial/COM,
target byte, catalog path, logs dir, stale threshold, idle cable release.

## Docs

- `docs/protocol/00-overview.md` — project map, RE conclusions, legal frame
- `docs/protocol/01-transport-framing.md` — wire protocol, commands, handshake
- `docs/protocol/02-data-model.md` — channels, params, tables, unit scaling
- `docs/protocol/03-hardware-session.md` — the hardware visit checklist/log
- `docs/protocol/04-mcp-server.md` — flags, tools, wiring, test layout
- `AGENTS.md` — entry point for AI agents working on this repo

## Tests

```powershell
dotnet test src\HaltechRead.sln   # 44/44, no cable needed
```
