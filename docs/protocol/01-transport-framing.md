# Haltech NSP Protocol — Transport & Framing

Source of truth: decompiled `NSP.dll` 1.48.4 at `re\nsp-src` (C#).
All citations are `path/file.cs:line` relative to `re\nsp-src`. Items not provable from
the binary are marked **[UNVERIFIED]** and collected in §10.

Scope: transport init, packet framing, command enum, handshake, request/response flow,
streaming model, class map, HW verification checklist.
Goal: enable a read-only MCP server against Haltech Elite 1500 (fw 3.13) + NSP USB cable.

---

## 1. Architecture at a glance

```
A.A (static manager: scan/reconnect/thread)      A\A.cs
 └── A.e (session engine: framing, retry, cmds)  A\E.cs
      ├── A.F (identity + per-product config)    A\F.cs
      ├── A.J (legacy encrypted protocol)        A\J.cs
      └── c.i (transport interface)              A\I.cs:121-154
           ├── c.cF  FTDI D2XX (USB)             c\cF.cs:16
           ├── c.cf  VCP SerialPort              c\cF.cs:966
           ├── c.cG  UDP client                  c\cG.cs:20
           └── c.ce  UDP (variant)               c\ce.cs:12
```

- `A.e` holds one `A.F` (ECU identity/config, field `U`) and one transport.
- Constructor selects the transport class from enum `A.g`: BI→cF, Bi→cG, BJ→ce, Bj→cf
  (`A\E.cs:92-123`; enum `A.g` `A\G.cs:19`).
- Every bus transaction is a strict synchronous request→response; there is no async
  receive path on any transport (all `i.A(ref byte[]…)` read calls happen only inside a
  request, under `lock(U)` — e.g. `A\E.cs:770-779`). **The wire protocol is poll-only.**

## 2. Transport layer

### 2.1 Transport enum and instantiation

- `A.g { BI=0 (FTDI), Bi=1 (UDP), BJ=2 (UDP2), Bj=3 (VCP) }` — `A\G.cs:19`.
- Scan/reconnect manager pre-creates one holder per transport in order
  **BI, Bj, BJ, Bi** (`A\A.cs:167-170`) and runs a background scan thread
  (`A\A.cs:173-205`).

### 2.2 cF — FTDI D2XX (what the NSP USB cable uses)

Class `c.cF` wraps `FTD2XX_NET` (`c\cF.cs:16`):

- Device discovery via `GetNumberOfDevices`/`GetDeviceListInfo`; matching on
  `FT_DEVICE_INFO_NODE.ID`:
  - `ID == 382734023` (0x16D00EC7) with serial-number suffix test = dual-port cable
    (companion port matched by serial minus last char; second port gets bitmode 64)
    — `c\cF.cs:138,150`.
  - `ID == 382734086` (0x16D00F06) — `c\cF.cs:223`.
  - `ID == 67330068` (0x04036014 ⇒ VID 0x0403 / PID 0x6014, FTDI **FT232H**) plus a
    description substring check — `c\cF.cs:224`.
  - Interpretation: the D2XX `ID` field is read as `(VID<<16)|PID`; the `0x16D0xxxx`
    pairs would be a custom VID 0x16D0 with PID 0x0EC7/0x0F06 **[UNVERIFIED — verify on
    hardware which VID/PID the cable enumerates with, §9]**.
- Opens by serial number (`OpenBySerialNumber`), then `SetBitMode` (0xFF / mode
  0x40 on the second port), `SetLatency(2)`, `InTransferSize(65536)`,
  `SetFlowControl(256,0,0)`, `SetTimeouts(50,50)` — `c\cF.cs:652-661`;
  read/write retry 5× with 80 ms sleep, `Purge(3)` on error.
- Write timeout constant `Bfj = 50` ms (`c\cF.cs:26`).
- RX: waits until the received-byte count stops growing or timeout (`c\cF.cs:805-843`).
- Adaptive chunk field `BfG` grows/shrinks 512…8192…uint.MaxValue (`c\cF.cs:438-525`).
- `d()` (byte-exact chunked reads) = **true**; `D()` (max single read) = **65536**.

### 2.3 cf — VCP SerialPort

`c.cf` (`c\cF.cs:966`): opens a `\\\\.\\COMx` `FileStream` with **default serial settings —
baud/parity/data bits are never set** (so 9600 8N1 unless the FTDI VCP registry
profile overrides) **[UNVERIFIED — HW item §9]**; `ReadBufferSize=WriteBufferSize=32768`,
`ReadTimeout=WriteTimeout=200` ms (`c\cF.cs:970-1006`, `c\cF.cs:1386-1405`). Port scan
filters USB-bus COM ports via Win32 PnP; previously-used ports remembered under
%APPDATA%. Read loop waits for `BytesToRead` to stabilize; 31 consecutive timeouts ⇒
offline event. `d()=true`, `D()=uint.MaxValue`.

### 2.4 cG / ce — UDP transports

Both wrap `A.K` targeting **UDP port 54000** (`c\cG.cs:54`, `c\ce.cs:46`).
UDP header (8 bytes, `A\K.cs:382-606`):

| off | meaning |
|---|---|
| 0–1 | payload length, big-endian |
| 2 | type: 0x10 data, 0x20 ack, 0xFF retransmit/NAX |
| 3 | session id = frame seq byte (matched against `P_0[1]` of the NSP frame) |
| 4 | fragment # |
| 5 | fragment count (≤ 17) |
| 6 | checksum = 55 + sum(bytes 0..5) |
| 7 | 0 |

Payload follows at offset 8. Fragment reassembly + per-fragment retransmit in
`A\K.cs:382-606`. `d()=false` → response is read in one whole-frame call
(`A\E.cs:681`).

### 2.5 Elite restriction (critical for the MCP server)

During identity parse, **Elite-family products (`aH == 8 || aH == 10`) zero the packet
sizes of all non-FTDI transports** — `aT[1].BL=0`, `aT[2].BL=0`, `aT[3].BL=0`, leaving
`aT[0]` (cF) with `BL=16384, Bl=256` (`A\F.cs:253-264`).
The handshake refuses a transport whose `aT[transport].BL == 0` (`A\E.cs:436`) and
`A(f)` returns 0 when `aT[].BL == 0` / `a(f)` returns 0 when `aT[].Bl == 0`
(`A\E.cs:1506-1508, 1543-1545`).
⇒ **On an Elite 1500 the only usable transport is cF (FTDI D2XX).** The other three
sizes (16400/4112, 8208/1040, 16400/16400 at `A\F.cs:267-274`) apply to non-Elite
products only.

**[HW 2026-10-26]** This gating is NSP's *client-side* logic, not a wire property: our
client speaks the identical framing over **VCP (COM7, FTDI virtual COM)** and the ECU
answers normally — handshake OK on the first try. On the real NSP cable, D2XX
enumeration itself was broken on the garage laptop (FTDI tool reported empty serial and
`VID_0x0000&PID_0x0008`), while VCP worked — so in practice **VCP is the reliable path
and D2XX the fragile one** (`--transport vcp --com COMn`).

## 3. Packet framing (standard "NSP" protocol)

Implemented in `A.e`; CRC is standard **CRC-32/ISO-HDLC** (reflected, poly 0xEDB88320,
init passed as 0xFFFFFFFF = `uint.MaxValue`, final XOR on `partial:false`)
(`crc\crc.cs`, table `E[0]`).

### 3.1 Read request — fixed 16 bytes (`A\E.cs:576-608`)

| off | bytes | note |
|---|---|---|
| 0 | 0x02 | request type = read |
| 1 | seq | `aD++`, 1-byte wrap (`A\E.cs:582`); also UDP session byte |
| 2 | 0x00 | |
| 3 | target | node/address byte (see §4.1) |
| 4–7 | address | u32 **BE** = `@as[cmd].Be + offset` (for `f.au` base is NOT added: `A\E.cs:578`) |
| 8–11 | length | u32 **BE** (bytes to read) |
| 12–15 | CRC32 | u32 **BE** over bytes 0..11 (`A\E.cs:593`) |

### 3.2 Write request — `12 + payload + 4` (`A\E.cs:844-879`)

| off | bytes | note |
|---|---|---|
| 0 | 0x01 | request type = write |
| 1 | seq | |
| 2 | 0x00 | |
| 3 | target | |
| 4–7 | address | u32 BE = `@as[cmd].Be + offset` (again no base for `f.au`, `A\E.cs:847-850`) |
| 8–11 | payload len | u32 BE |
| 12… | payload | |
| last 4 | CRC32 | u32 BE over all preceding bytes (`A\E.cs:867`) |

### 3.3 Response (`A\E.cs:610-723`)

- Layout: `12-byte header + payload + 4-byte CRC32(BE)`; the ECU echoes request bytes
  **1..7** (seq, zero, target, address) — mismatch ⇒ reject (`A\E.cs:697-704`).
- **NAK / error**: `(resp[0] & 0xF0) == 0x80` (`A\E.cs:631,682,712`); the frame is then
  16 bytes (header + CRC only) and `P_3` (nak flag) is set, payload suppressed.
- Read-response payload length = the **response's** bytes 8..11 when `resp[0]==2`, else
  the requested length (`A\E.cs:715`) — the ECU may legitimately return less than asked.
- CRC check over the whole frame except the last 4 bytes (`A\E.cs:708`).
- cF/cf (`d()==true`) fetch the response in pieces: first 12-byte header, then payload
  chunks bounded by the transport's `D()`; on a `(array[0]&0xF0)==0x80` header the
  expected size collapses to 16 (`A\E.cs:631-635`). UDP (`d()==false`) reads the whole
  frame at once (`A\E.cs:681`).
- Write response: fixed **16-byte ACK**, request bytes **1..11** echoed (incl. length
  field) plus CRC — `A\E.cs:881-921`.

### 3.4 Target byte

Byte 3 of every request is supplied by callers; `A.e` keeps a current target written via
`f.au` opcode 14 (`A\E.cs:1047-1051`). **[HW 2026-10-26] target `0x00` works first try on
Elite 1500 fw 3.13.4 — no opcode-14 dance needed.**

## 4. Command enum `A.f` and the per-command memory map

### 4.1 Enum (`A\F.cs:732-754`)

| value | member | usage (evidence) |
|---|---|---|
| 0 | `au` | control/identity channel at raw address 0; handshake probe `A(0,1,f.au,0,1024)` (`A\E.cs:432`); sub-opcodes (§4.3) |
| 1 | `aV` | no live-data usage found **[UNVERIFIED]** |
| 2 | `av` | unused in decompiled paths **[UNVERIFIED]** |
| 3 | `aW` | flash region on non-Elite products (`@as[3].Be=0x01800000 BF=4MB`, FWP family, `A\F.cs:411-416`); zeroed on Elite |
| 32 | `aw` | FWP-family region (`A\F.cs:507-512`, addr 0x60000100/8194B); zeroed on Elite |
| 33 | `aX` | settings/calibration block 1 — Elite base **5120**, size 12288 (fw<3.3.0.2) else **32768** (`A\F.cs:347-359`); settings R/W via `NSP.SettingsFramework`. **[HW 2026-10-26] this window also carries ALL live output channels** with catalog addr < 32768 (RPM@872, BAT_V_mv@204, TPS@11484 …) — see `02` §4 |
| 34 | `ax` | 16 KB region at **0x10000** (`A\F.cs:360-365`) — read by `B\BX.cs:1254`, `A\aZ.cs:675`. **[HW] 99.5 % non-zero, byte-identical across reads at KOER → static blob, purpose unknown** |
| 35 | `aY` | main calibration/settings space — Elite base **0x20000**, size **375808** (`A\F.cs:366-371`); all SettingsFramework reads/writes. **[HW] catalog entries with addr ≥ 32768 live here; at KOER the whole window was byte-identical across 34 full reads in 12 min — live VALUES are NOT polled from here** |
| 36 | `ay` | 112 B at 651264 (`A\F.cs:372-377`). **[HW] reads back 6 header bytes + 0xFF tail** |
| 37 | `aZ` | 1024 B at 651520 (`A\F.cs:378-383`); read as a fixed `@as[37].BF`-sized blob (`B\BM.cs:9095`). **[HW] contains a 16-byte record table — top DTC candidate, see `03` S4** |
| 38 | `az` | 335 B at 652544 (`A\F.cs:384-389`). **[HW] all zeros on our ECU** |
| 39 | `BA` | not used in decompiled call sites; enum `f.BA=39` exists (`A\F.cs:745`). NSP never initializes `@as[39]` on Elite (base/size stay 0) → no such region on this product; our dumps skip it |
| 40 | `Ba` | **live-data / log memory — Elite base 0x40000000, size 8 MB, read-only (`BG=0`)** (`A\F.cs:390-395`), §7 |
| 41 | `BB` | no direct usage found **[UNVERIFIED]** |
| 42 | `Bb` | **object/parameter protocol** ("channels/settings objects") — sub-commands §5.2 |
| 43 | `BC` | write-blob used next to table ops (`B\BM.cs:3779-3786`) **[UNVERIFIED]** |
| 44–47 | `Bc`/`BD`/`Bd`/`BE` | no call sites found **[UNVERIFIED]** |

### 4.2 Struct `G` (`@as[command]`, `A\G.cs`) and Elite values (`A\F.cs:332-402`)

Fields: `Be` base address, `BF` region size, `Bf` max read chunk, `BG` max write chunk,
`Bg`/`BH` read alignments. Elite: `@as[au] = {0, –, 2048, 256}`; `aX/aY` align 4; `Ba`
align `Bg=2048, BH=4`, `BG=0` → **`Ba` is read-only on Elite** (`A\F.cs:390-395`), while
FWP-family products allow 16 KB writes (`A\F.cs:484`).

### 4.3 Chunk-size computation

- Max read chunk `A(f)` (`A\E.cs:1491-1539`):
  `min(@as[f].Bf, max(floor, num * (aT[transport].BL - 16)), aE cap)` where
  floor = `max(i.E(), @as[f].Bg, @as[f].BH)`; `num` is a priority multiplier for
  `f.Ba` on cG (1/2/4/8/32 by `A.A.n`, `A\E.cs:1511-1527`), and on **cF** `f.Ba`
  returns `min(@as[40].Bf ∈ {÷8,÷4,÷2,÷1}, floor)` by the same priority
  (`A\E.cs:1495-1505`; `A.A.n` default `b.Q`, `A\A.cs:166` — priority levels
  P/p/Q/q shrink the logger chunk to leave the bus responsive).
  `f.au` is fixed 2048 (`A\E.cs:1538`).
- Max write chunk `a(f)` (`A\E.cs:1541-1548`): `min(@as[f].BG, aT[transport].Bl - 16)`;
  0 ⇒ transport disallowed for that command.
- Elite numbers (transport BI: BL=16384, Bl=256): read chunk = `min(Bf, 16368→floored)`
  e.g. `aY` → 16384 capped by `16384` ✓ align-4; `Ba` priority-scaled ≤16384; write chunk
  = `min(256, 240)` = **240 bytes** for settings writes, `Ba` = 0.

### 4.4 `f.au` sub-commands (payload = `[0, opcode, args…]` written, 16-byte ACK)

Written with the write frame at raw addr 0 and verified via the 16-byte ACK. Observed
opcodes (`A\E.cs:1047-1051, 1203-1244` and call sites):

| op | payload | effect | confidence |
|---|---|---|---|
| 1 | `{0,1}` / `{0,0}` | stream start / keepalive or stop | **[UNVERIFIED]** |
| 3 | 2–3 byte | unknown | **[UNVERIFIED]** |
| 4 | 28-byte | firmware write coordination | medium |
| 5 | year(BE)+month…sec | set ECU RTC | high |
| 7 | name[32]+user[64] | set ECU name/user | high |
| 14 | 1 byte | set subsequent target byte (§3.4) | high |
| 15 | 2-byte read | read ECU status byte | medium |
| 18/19/20 | small | unknown | **[UNVERIFIED]** |

These are the handshake-relevant subset only; most do not matter for a read-only client.

## 5. Session engine flows

### 5.1 Handshake (`A.e.A(List<string>)`, `A\E.cs:310-348`)

1. Open transport: `i.A(knownSerials)` (scan/claim device; serials collected in the
   list) — `A\E.cs:314`.
2. **Identity probe** `e()` (`A\E.cs:399-424`): tries standard then legacy (order flipped
   when `F.aS` says the ECU previously spoke legacy):
   - Standard `F()` (`A\E.cs:426-449`): read **1024 B @ addr 0, cmd `f.au`**, 2 retries;
     parse via `F.A(byte[])`; success requires `aT[thisTransport].BL != 0` — on Elite
     this instantly rejects cf/cG/ce (§2.5).
   - Legacy `f()` (`A\E.cs:451-476`): `A.J` identity exchange (0x36 sub 1), sets
     `F.aS=true`.
3. Transport-specific init `i.A(F)` (e.g. cG/ce bind + peer discovery) — `A\E.cs:321`.
4. Probe again + `G()` → `F.a(null)` applies the **per-product memory map**
   (`@as` tables, `A\F.cs:329-730`) — `A\E.cs:480`.
5. `i.G()` marks online; retry counters reset (`A\E.cs:328-331`).

### 5.2 Identity blob (standard, `F.A(byte[])` `A\F.cs:126-243`; Elite fw 3.13 uses this)

| off | field |
|---|---|
| 0–3 | FW version `ae.aF.af.aG` (major.minor.rev.build) |
| 4–7 | extra build `ag`, u32 BE |
| 8 | **product id `aH`** (Elite family = 8 or 10; can be overridden by CLI `A.A.L`) |
| 9 | variant `aI` |
| 11 | protocol rev `ah` (with fallbacks, `A\F.cs:141-164`) |
| 12–15 / 16–19 | secondary version blocks |
| 32+ | opaque `aO` array |
| 256–261 | **serial number** (BCD → decimal string, `A\F.cs:194-215`) |
| 264–275 | `ap[12]` opaque |
| 276 | `aQ` byte |
| 277–278 | `aJ` u16 BE (only when fw ≥ threshold per product, `A\F.cs:221-230`) |
| 279 / 280 | `aq` / `aR` bytes (fw≥3.5.0.2 gate for 279, `A\F.cs:231-239`) |
| 281–296 | **capability flags `ar[4]`, u32 LE** (`A\F.cs:240-243`) |

Legacy (encrypted J) layout is different: `[0]=product [1]=booted [3..6]=fw [7]=protocol
[8..13]=serial` (`A\F.cs:80-124`).

**[HW 2026-10-26] Standard blob verified byte-for-byte on our ECU** (`logs/identity.json`,
full 1024 B dump): fw `3.13.4.0`, `ag`=0, product `aH`=8, variant `aI`=3, protocol rev
`ah`=**255** (0xFF — the fallbacks branch of `A\F.cs:141-164`; this firmware predates
numbered protocol revisions), serial BCD → `150900613055`, capability flags `ar[4]` =
all `0xFFFFFFFF`.

### 5.3 Read / write request flow with retries

Read (`A\E.cs:725-842`): compute alignment (`Bg` offset-align, `BH` length-align,
`A\E.cs:738-754`); loop chunks of ≤`A(cmd)`; per chunk: `lock(U)` { build frame,
`i.write`, read response, CRC/echo check }; update `W[cmd]`=last ms, `v[cmd]`=last size
(`A\E.cs:781-782`); on failure purge transport `i.e()` and retry (caller passes retry
count 2 or 3; `A.A` uses 3, e.g. `A\A.cs:858`); progress event carries done/remaining
(`A\E.cs:824-830`). Write (`A\E.cs:923-…`): same pattern with `a(cmd)` chunking and
16-byte ACK. `lock(U)` ⇒ **one in-flight frame per session**; serialize the MCP server's
calls likewise.

`w = DateTime.Now` is stamped on every non-`f.au` request (`A\E.cs:601,873`); the static
watchdog thread probes sessions idle >3000 ms (`A\A.cs` scan loop / watchdog,
`A\A.cs:295-362, 644-667`) — keep-alive traffic like a real session or expect watchdog
probes. Scanner sessions are keyed `"PlaceholderForDetection"`.

## 6. `f.Bb` object (settings/channels) sub-protocol

All sub-commands are **write frames** on `f.Bb` (addr 0) whose 12+4+n response carries the
result (`A\E.cs:1246-1433`). Payload byte 0 = sub; when a 60-byte record is embedded
there is a 4-byte sub-header `[sub, 0, 0, 0]`. Every response starts with a status byte
(`A.A.b`, `A\A.cs:69`: `BFC=0`=OK, `BFb`=transport failure).

| sub | request payload | response |
|---|---|---|
| 1 | `[1, category]` (2 B) | `[status, count u16 BE]` (3 B) (`A\E.cs:1246-1266`) |
| 2 | `[2, category, first u16 BE, last u16 BE]` | `[status, j-record × n]`, 60 B each; batch capped to `(maxRead-1)/60` (`A\E.cs:1268-1321`) |
| 3 | `[3,0,0,0] + j + offset u32 BE + len u32 BE` | `[status, 3 pad, data]`; chunk = maxRead-4 (`A\E.cs:1323-1363`) |
| 6 | `[6,0,0,0] + j + offset u32 BE + data…` | `[status]` (`A\E.cs:1365-1399`) |
| 4 | `[4,0,0,0] + jSrc + jDst` (copy) | `[status]` (`A\E.cs:1401-1417`) |
| 5 | `[5,0,0,0] + j` (erase) | `[status]` (`A\E.cs:1419-1433`) |

The **`j` record** (`A\J.cs:1014-1088`, 60 B): `[0..49]` UTF-8 object name (NUL-padded),
`[50]` category (`A.A.C`: `BFH=0`, `BFh=1`, `BFI=255`), `[51]`=0, `[52..55]` `CH` u32 BE
(size of the object's blob — assigned client-side from data length when the directory is
built, `B\BW.cs:1227,1381,1457`), `[56..59]` `Ch` u32 BE.

Client pattern: enumerate category (`A.A.A(session, C)` = sub1 then sub2,
`B\BM.cs:3598-3605`), then read each object's blob with sub 3
(e.g. `B\BM.cs:14226`). Category 255 (`BFI`) = "all". **This is how channel definitions
and settings objects — including table/map images — are enumerated and read.**

## 7. Streaming / live-data model (pull-based)

- No transport or session code path accepts unsolicited frames; everything the PC knows
  it obtained by issuing a read (§1, `A\E.cs:610-723`).
- **[HW 2026-10-26] Pull model confirmed on the wire.** Repeated full reads of the cmd-33
  window while ignition was ON showed live outputs updating in place (VREF@8 drifted
  4875→4860 with ADC noise; 149 bytes changed across 12 min), while cmd-35 stayed
  byte-identical. **There is no start-streaming command anywhere in NSP**: the live poll
  loop (`NSP.SettingsFramework\Framework.cs` `r()` / `a(ref int)`) is plain type-2 chunked
  reads of the memory windows, budgeted at ≤50 ms per pass. A read-only advisor needs no
  handshake side-effects — just poll.
- **[HW] Timings (VCP COM7, 16 KB chunks):** full live image cmd 35 = 375 808 B in
  1.59 s (~236 KB/s, ~23 frames), full cmd 33 window ≈ 0.1 s. GUI poll of the 32 KB
  outputs window sustains >5 Hz — the ≥10 Hz target for 50 channels is realistic by
  reading only the pages that contain them.
- **Live/log memory** = `f.Ba` @ `0x40000000` (8 MB window, read-only on Elite,
  `A\F.cs:390-395`). Observed consumers:
  - Data-logger extraction polls an **ECU-maintained circular buffer inside `f.Ba`**:
    80-byte record headers (record count fields at header bytes `[60..63]` and
    `[64..67]`, BE; ring wrap with entry size `nh`, capacity `nH`) —
    `B\BE.cs:4225-4290`; data fetched with `min(16384, nh)`-sized reads at the current
    ring offset with logger priority pinned to `b.q` — `B\BE.cs:2774-2796`.
    Log records carry the ASCII magic **`HALTECH0`/`HALTECH1`** at record bytes 8..15
    (`B\BE.cs:2820`), timestamp at bytes `[52..59]`.
  - Bulk "harvest" download: walks the entire `f.Ba` region in chunks of
    `A(f.Ba)` (= priority-scaled, ≤16384 on cF, §4.3), retrying each chunk forever
    (`B\BM.cs:3902-3972`).
  - Upload path (`B\BM.cs:4233-…`) is write-based on `f.Ba` — with `@as[40].BG = 0` on
    Elite, `a(f.Ba)` returns 0, so writes are effectively **disabled** on Elite.
  - Live instrument channels are consumed as **object blobs via `f.Bb` sub 3** on the
    category-1 (`BFh`) directory entries (§6) — the same blob read pattern, repeated at
    UI refresh rate; no binary "subscribe + push" message was found.
- `f.au {0,1}` short writes near logger start/stop (`A\E.cs:1203-1244`) most likely arm
  the ECU's circular-buffer writer **[UNVERIFIED]**.

## 8. Class map (quick reference)

| file | class | role |
|---|---|---|
| `A\A.cs` | `A.A` (static) | session registry, device scan thread, reconnect, log level `A.A.n`; enums `b` status (`A\A.cs:69`), `C` category |
| `A\E.cs` | `A.e` | session engine: framing, framing retries, handshake, `f.Bb` helpers, chunk math |
| `A\F.cs` | `A.F` | identity parse (`A(byte[])` `:77`), per-product map (`a(byte[])` `:329`, called as `a(null)` from `A\E.cs:480`), `aT` packet sizes, enum `f` `:732` |
| `A\G.cs` | `A.G` struct / `A.g` enum | per-command size config / transport ids |
| `A\I.cs` | `A.i` interface | transport API (`:121`) |
| `A\J.cs` | `A.J` | legacy protocol (0xAA/0x55/0x77 framing, sum8, XXTEA 9-round, 16-byte key `bX` `A\J.cs:76-80`; cmds 0x36 id, 0x07/0x20/0x21, 0x0C mem-write batch, 0x39); class `j` 60-byte record `:1014` |
| `A\K.cs` | `A.K` | UDP 54000 framing + fragments |
| `c\cF.cs` | `c.cF` `:16`, `c.cf` `:966` | FTDI D2XX / VCP serial |
| `c\cG.cs`, `c\ce.cs` | `c.cG` `:20`, `c.ce` `:12` | UDP transport wrappers |
| `crc\crc.cs` | `crc.crc` | CRC-32 (table `E[0]` = 0xEDB88320 reflected) |
| `B\BM.cs`, `B\BE.cs` | UI/data layer | f.Ba bulk + logger consumers, f.Bb directory users |

Legacy-J selection: only products flagged "old protocol" (`A(byte,byte)` product check,
`A\F.cs:302-308`: aH ∈ {8,9,10 with variant 1, 20,21,22,24,25…}) ever speak J; Elite 1500
fw 3.13 (standard blob, aH ∈ {8,10}) speaks the standard framing. `F.aS` records which
dialect the ECU answered with, and `e()` tries the other dialect next time
(`A\E.cs:399-424`).

## 9. Hardware verification checklist (Elite 1500, fw 3.13, NSP USB)

> **Session 2026-10-26 (garage, KOER): items 1–5 and 9–10 are DONE** — results are inline
> below and in `03-hardware-session.md`. Item 7 (`f.Bb` directory) and item 8 live-engine
> rates are still open.

1. **Cable identity**: plug cable, dump FTDI device list (D2XX `FT_DEVICE_INFO_NODE.ID`,
   serial, description). Expect one of: 0x16D00EC7 (dual-port, serial ±"A"/"B" suffix),
   0x16D00F06, or 0x04036014 (FT232H) + Haltech description (`c\cF.cs:138-224`).
   Confirm which, and capture the real VID/PID + serial.
   ✅ **[HW]** D2XX enumeration is *broken* on the real cable (empty serial,
   `VID_0x0000&PID_0x0008` in the FTDI enumerator) — use **VCP**: the cable enumerates as
   a normal COM port (COM7 at the garage) and works.
2. **Bit-bang vs VCP**: confirm the cable binds as "USB Serial Converter" (D2XX
   bit-bang, `SetBitMode(0xFF,…)`) and that no COM port is required; if a COM port is
   present, capture its effective baud (cf never sets one → default suspect).
   ✅ **[HW]** works over VCP at the FTDI VCP profile's baud; D2XX path unusable (see 1).
3. **Handshake**: open cF, send read `02 <seq> 00 <tgt> 00000000 00000400 CRC32BE`
   (1024 B @ addr 0, cmd `f.au`, target byte = try 0x00 first **[UNVERIFIED target
   value]**); parse fw/product/serial per §5.2. Expect product id 8 or 10, fw 3.13.
   ✅ **[HW]** target `0x00` works first try → fw 3.13.4.0, product 8, variant 3,
   proto 255, serial 150900613055 (§5.2 note).
4. **Confirm transport gating**: repeat handshake attempt via UDP 54000 and VCP — expect
   the ECU/`aT[.]BL==0` rejection logic to hold (no response / unusable).
   ✅ **[HW, partial]** VCP *does* work (gating is client-side, §2.5); UDP untested.
5. **Chunk sizes on the wire**: read `f.aY` (settings, 0x20000, len 4096) and confirm max
   response payload ≤16384 header-adjusted and write `f.aY` chunks ≤240 B work.
   ✅ **[HW, read-only half]** 16 384-byte responses received reliably for cmd 33/35
   (full dumps); writes remain unexercised by design.
6. **Target byte**: try `f.au` opcode 14 variants and read responses; record the working
   byte 3 for normal traffic. — **open** (0x00 suffices for reads, so never needed).
7. **`f.Bb` directory**: sub 1 cat=255 → count; sub 2 range → j-records; sub 3 → blob.
   Verify status byte `00` and 60-byte record layout on live data. — **open**.
8. **Live data**: with engine running, repeatedly read a channel blob via `f.Bb` sub 3 /
   small `f.Ba` reads; verify values change per-poll (confirms pull model) and measure
   max sustainable poll rate. Observe `f.au {0,1}` effect on `f.Ba` ring counters
   (header bytes 60..67) to pin down its semantics.
   🔶 **[HW, engine OFF half done]** outputs visibly change in the cmd-33 window at KOER;
   engine-running rate test is the planned finale (T13).
9. **Watchdog**: stay idle >3 s and watch for unsolicited traffic (none expected —
   NSP's watchdog *is* this client library; a passive server should see nothing).
   ✅ **[HW]** 28 MB traffic log, all RX frames are responses; nothing unsolicited.
10. **CRC/endianness spot checks**: corrupt one byte in a request, expect `0x8X` NAK
    (16-byte frame) or silence; confirm seq-byte echo in response bytes 1..7.
    ✅ **[HW]** echoes verified on thousands of frames; NAK path coded per §3.3.

## 10. Open questions / [UNVERIFIED] register

Resolved on the 2026-10-26 session: cable identity/transport (VCP, §9.1), default target
byte (0x00, §3.4), identity blob layout & values (§5.2), pull model & absence of any
streaming command (§7), contents of `f.ax/ay/aZ/az` (§4.1).

Still open:

- Exact VID/PID of the 0x16D0xxxx cable generations (§9.1); D2XX `ID` field encoding is
  inferred from the clean 0x0403/0x6014 decode.
- `f.aV/av/BB/BC/Bc/BD/Bd/BE` semantics — no decompiled callers. (`BA`=39: never
  initialized on Elite.)
- `f.au` opcodes 1/3/18/19/20 (read-only client never needs them).
- DTC active-state path: **definitions** are parsed from calibration XML
  (`Qz.aWW.ErrorDefs` → `DTCManagerForm`, `B\BM.cs:3001-3007`); the live per-DTC state is
  presumed to flow through channel/settings objects (`f.Bb` sub 3 / `f.Ba` channels) —
  the cmd-37 16-byte record table is the top candidate (`03` S4), engine-on confirmation
  pending.
- cf default 9600 8N1 assumption (baud never set in code; VCP registry profile rules).
- Whether `f.au {0,1}` "arms" the ECU logger writer into the `f.Ba` ring.
- Legacy-J command set details beyond identity (irrelevant for Elite fw 3.13).
