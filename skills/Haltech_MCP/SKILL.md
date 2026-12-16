---
name: Haltech_MCP
description: Read-only window onto a Haltech Elite ECU (Elite 1500 over the NSP USB cable protocol): connection identity, live channel values, fuel/ignition maps, DTCs, settings-catalog search and a strip-chart logger with event rules. Use when asked what the ECU or engine reports, to record a drive, or to inspect a calibration. There is no write path - tuning edits happen in Haltech NSP, the AI advises.
---

# Haltech_MCP skill

Companion skill for the **haltech-read** MCP server (headless `HaltechRead.Mcp.exe`
on stdio — the AI client spawns it and talks JSON-RPC over stdin/stdout).
Install next to the server client:

| Client | Personal skill folder | Project alternative |
| --- | --- | --- |
| OpenCode | `~/.config/opencode/skills/Haltech_MCP/` | `.opencode/skills/Haltech_MCP/` |
| Codex | `~/.agents/skills/Haltech_MCP/` | `.agents/skills/Haltech_MCP/` |
| Claude Code | `~/.claude/skills/Haltech_MCP/` | `.claude/skills/Haltech_MCP/` |

OpenCode also reads the compatibility folders (`.claude/skills`, `.agents/skills`),
and any directory can be added with the `skills` array in `opencode.json`
(e.g. `"skills": ["<repo>/skills"]` points straight at a clone without
copying). The skill id is the directory name: `Haltech_MCP`.

## Wiring this server in OpenCode (V2)

```sh
# --com COMn is an optional pin; unpinned, the first hardware call probes
# the COM ports and the Haltech's identity answer picks the right cable.
opencode mcp add haltech --global -- "<repo>\...\HaltechRead.Mcp.exe" --transport vcp
```

Manual config form lives under `mcp.servers` (not directly under `mcp`):
`{ "type": "local", "command": ["…HaltechRead.Mcp.exe", "--transport", "vcp"] }`.

OpenCode namespaces tools as `<server>_<tool>`; under the default Code Mode the ten
tools appear as `tools.haltech.<tool>` inside `execute` — same names, same semantics.
A second MCP server in the same session (another ECU, a CAN logger) coexists: the
prefix keeps them apart. Real time means: `status` (connects) → `refresh` → `live`
with names; `status` also reports snapshot age, and `logger` covers trends over a
whole run.

## What this server is

A **read-only** window onto one Haltech Elite ECU (verified on Elite 1500, fw 3.13.4)
speaking Haltech's NSP wire protocol over the USB cable. It pulls region images into
RAM (calibration + live outputs from cmd-33 window, live settings from the cmd-35
window) and answers every read tool from that snapshot without touching the bus.
**No write path exists anywhere in the stack.** Values you recommend are applied by
a human in Haltech NSP; the server's job is to tell the truth about the ECU now.

## First connection ritual

1. `status` - identity (product, firmware, serial), serverVersion (which build
   answers), catalog stats, snapshot age. The first call connects the cable.
   If it fails, read the error: D2XX with an empty FTDI serial means use the
   VCP transport (`--list` shows what exists).
2. Then and only then read channels / maps / DTCs. `refresh` re-pulls both region
   images (seconds); every other read tool is instant from RAM.

## Tool map (10 tools)

| Tool | Purpose | Key arguments |
| --- | --- | --- |
| `status` | identity, catalog stats, snapshot freshness; connects on first call | `refresh` (bool) |
| `refresh` | pull cmd-33 + cmd-35 region images, rebuild snapshot | - |
| `channels` | live (global) channel list decoded from snapshot | `query`, `menu`, `limit` |
| `live` | decoded current values for named/id channels | `ids`, `names` |
| `maps` | fuel/ignition tables: `list` enumerates, `read` returns cells | `action`, `id`/`name`, `slice`, `grid` |
| `params` | settings-catalog search (read-only view of tuning) | `query`, `menu`, `includeTables`, `limit` |
| `dtcs` | active DTC codes + non-zero severity cells + definition index | `fullDefinitions` |
| `log` | raw bytes of the logger/oscilloscope memory (cmd 40) | `offset`, `length` |
| `cable` | `status` / `release` (free port for NSP) / `connect` | `action` |
| `logger` | strip-chart recorder: start/stop/status/stats/events + CSV + rules | `ids`/`names`, `periodMs`, `csv`, `rules` |

## Data semantics you must not get wrong

- **Sentinels**: not-ready readings arrive as raw sentinels (wideband INT32_MIN,
  ECU internal temp raw 0). They display as «-» / empty CSV field and are excluded
  from chart, stats and event rules - never report them as real temperatures.
- **Out of range**: catalog MIN/MAX are raw thresholds; a reading outside them gets
  `outOfRange: true` but is still a real value (display normally, flag it).
- **Two regions**: calibration + all live outputs live below address 32768 (cmd-33
  window); live settings above (cmd-35). The logger only re-pulls the windows its
  channels need, hence ~250 ms cycles for live-only channel sets.
- **Deci-units**: some channels are deci-Kelvin / deci-scale internally; the decoded
  `value`/`display` fields are already scaled - quote those, not raw.
- **KOER sanity reference** (engine off, ignition on): RPM 0, battery ~11.9-12.0 V,
  coolant ~27 C, intake ~20 C, ECU temp ~54 C, TPS ~2-3 %, wideband «-» until the
  engine runs. If these disagree wildly, suspect the cable or the snapshot age.

## Cable exclusivity

The USB cable has exactly one owner at a time. `cable release` frees it for Haltech
NSP while the server and its snapshot keep working; `cable connect` takes it back.
Two server processes are two owners - run one, not both, against the same cable.
The server also frees the port by itself after an idle period (default 60 s,
`--idle-release`, 0 = never): snapshot reads keep answering from RAM and the
next cable-touching read reconnects - NSP can hold the port in between.

## Logger recipe (recording a run)

1. `logger start` with `names` or `ids` (e.g. RPM, coolant, intake, ECU temp, TPS,
   wideband, knock), `periodMs` 250 for live-only sets, `csv: true` (lands in the
   logs directory as `record-<timestamp>.csv`), optional `rules`
   (`below`/`above`/`rising` + `threshold`, `minDurationMs`, `hysteresis`).
2. While running: `logger status`, `logger events` for rule hits.
3. `logger stop`, then `logger stats` for min/max/avg per channel.
4. The CSV and traffic logs land in the configured logs directory - send them
   back for offline review.

## Guardrails

- Never promise an edit: there is no write tool. Recommend, verify, re-read.
- Errors name the field or the cause; pass them through verbatim, do not
  paraphrase away the detail.
- «No ECU snapshot yet» from a tool means: connect + refresh first, not a bug.
- Map axis linking and DTC definition semantics are hardware-pending: say so when
  quoting them instead of asserting.
- A successful tool response is not proof the calibration is good; verification is
  done on the car (see docs/protocol/03).
