# Haltech read-only MCP — agent entry point

This repo is a **read-only** MCP server for Haltech Elite ECUs (verified on
Elite 1500, fw 3.13.4) speaking the reverse-engineered Haltech NSP wire
protocol over the USB cable. There is no write path anywhere in the stack —
tuning edits happen by hand in Haltech NSP; the server tells the truth about
the ECU now, and the AI advises.

## Product shape

- `src/HaltechRead.Mcp` — the product: headless stdio MCP exe, 10 read-only
  tools, strip-chart logger. One process owns the ECU cable; `status` reports
  `serverVersion` (`1.0.0+<git sha>`).
- `src/HaltechRead.Protocol` — NSP framing, CRC, session, identity blob.
- `src/HaltechRead.Core` — catalog model, value decoding, unit scales,
  snapshot, logger stats/events.
- `src/HaltechRead.Transport` — links: FTDI D2XX, VCP COM, replay (offline
  dumps), simulate (catalog-driven animated fake ECU).
- `src/HaltechRead.Tests` — 44 tests, all green without a cable.
- `tools/extract_nsp_catalog.py` — regenerates the settings catalog from the
  proprietary NSP `.hdef` (needs Haltech NSP installed).
- The old WPF GUI is gone (it was a verification harness): everything it did
  is reachable through the tools or CLI flags (`--list`, `--dump`,
  `--selftest`, `--print-tools`).

## The skill

`skills/Haltech_MCP/SKILL.md` is the companion skill (id `Haltech_MCP`):
tool map, sentinel / out-of-range semantics, KOER sanity reference, cable
exclusivity, logger recipe, guardrails. Install it for your client:

| Client | Personal folder | Project folder |
| --- | --- | --- |
| OpenCode | `~/.config/opencode/skills/Haltech_MCP/` | `.opencode/skills/Haltech_MCP/` |
| Codex | `~/.agents/skills/Haltech_MCP/` | `.agents/skills/Haltech_MCP/` |
| Claude Code | `~/.claude/skills/Haltech_MCP/` | `.claude/skills/Haltech_MCP/` |

OpenCode can also point straight at the repo: `"skills": ["<repo>/skills"]`
in opencode.json.

## Wiring the server

```sh
# build once (also produces the self-contained win-x64 release):
dotnet publish src/HaltechRead.Mcp -c Release -r win-x64 --self-contained

# register with the client (the client spawns and manages the server):
# --com COMn / --serial <s> are optional pins; unpinned, the first hardware
# call probes the environment and finds the Haltech itself (identity answer).
opencode mcp add haltech --global -- "<repo>\src\HaltechRead.Mcp\bin\Release\net9.0\win-x64\publish\HaltechRead.Mcp.exe" --transport vcp
```

One cable, one owner: the client spawns the server and the server lives with
the session — never run two server processes against the same cable at once.
`cable release` / `cable connect` hand the port to Haltech NSP and take it
back without restarting the server. Idle auto-release (default 60 s;
`--idle-release 0` disables) frees the port for NSP on its own — the next
read reconnects, the snapshot keeps answering from RAM. Full client matrix:
`docs/mcp-clients.txt`.

## Real-time readings

`status` (identity + serverVersion + snapshot age; connects on first call) →
`refresh` → `live` with channel names (RPM, coolant, intake, ECU temp, TPS,
wideband). Trends over a run: `logger start` with ids/names and `periodMs`,
then `logger stats` / `events`. Compare-with-NSP or compare-with-CAN-bus
workflows: read both sides, diff the values; do not trust either side alone.

## Catalog

`re/cache/elite1500_3_13_4.json` ships with the repo — derived from the
proprietary NSP `.hdef` (19,312 records: 3,181 live channels, 1,596 tables,
228 unit scales). Only `re/nsp-src` (the decompiled NSP code) stays local;
the `re/nspx` helper sources ship too. Regenerate when the definition
changes (needs NSP installed):

```sh
dotnet build re\nspx -c Release   # once — the helper loads NSP.dll at runtime
python tools/extract_nsp_catalog.py --hdef "C:\ProgramData\Haltech\Nexus\Definitions\Elite1500_3.13.4 - Release.hdef" --out re/cache/elite1500_3_13_4.json
```

## Docs

`docs/protocol/00-overview.md` — project map and RE conclusions; `01` —
transport/framing; `02` — data model; `03` — hardware visit checklist;
`04` — MCP server (flags, tools, wiring). `README.md` — human entry point.
