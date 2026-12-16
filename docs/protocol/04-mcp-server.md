# 04 — MCP-сервер `haltech-read` (Фаза 1)

READ-ONLY MCP-сервер поверх Haltech Elite 1500. Фрейминг/сессия/декодирование/единицы —
как в `01`/`02`; транспортный выбор и порядок проверки железа — `03`.

## Железная гарантия read-only

В решении физически нет ветки записи: `Frame` строит только запросы type=0x02 (read),
`EcuSession` имеет только `ReadIdentity/ReadMemory/ReadRegion`, ответы с флагом записи
отвергаются. Инструменты MCP не имеют параметров, способных что-либо изменить;
подстройка калибровок — только в NSP.

## Сборка и запуск

```powershell
dotnet build src\HaltechRead.sln
dotnet run --project src\HaltechRead.Mcp -- --list        # посмотреть кабель/COM-порты
dotnet run --project src\HaltechRead.Mcp -- --selftest    # офлайн-самопроверка
dotnet run --project src\HaltechRead.Mcp -- --dump        # сессия у машины: handshake +
                                                          # полные дампы регионов в logs/
```

Headless-сервер без флагов садится в stdin/stdout (newline-delimited JSON-RPC 2.0,
«рукописный» MCP: `initialize`, `tools/list`, `tools/call`, `ping`; протокол
`2025-03-26`). Флаги (или `haltech.config.json` рядом с exe, или файл после `--config`):

| флаг | смысл |
|---|---|
| `--transport d2xx\|vcp\|replay\|simulate` | D2XX — как у NSP; VCP — COM-порт; replay — офлайн-дампы; simulate — анимированный «эмулятор» из каталога (проверка логгера без машины) |
| `--serial <FTDI serial>` | D2XX-устройство (`--list` покажет серийники) |
| `--com <COMn>` | VCP-порт — optional pin; unpinned, the first hardware call probes the COM ports and picks the Haltech by its identity answer (cached per process) |
| `--replay-dir <dir>` | папка с `dump_cmd0/33/35.bin` (дампы шага S2; генерятся `--dump`) |
| `--target <byte>` | байт target в кадре (гипотеза 0x00, проверяется в S1) |
| `--catalog <json>` | каталог настроек (генерит `tools/extract_nsp_catalog.py`) |
| `--logs <dir>` | папка raw-трафика (по умолчанию `./logs`, gitignored) |
| `--idle-release <sec>` | close the cable handle after this many idle seconds (NSP takes the port; the next read reconnects); 0 = never, default 60 |

### Headless-сервер: stdio — единственный режим

Один процесс `HaltechRead.Mcp.exe` = единственный владелец кабеля; клиент
(OpenCode / Codex / Claude Code / любой stdio-клиент) сам его спавнит и
говорит с ним по stdin/stdout. Кабель — флагами `--transport`/`--com`/
`--serial` или через `haltech.config.json` рядом с exe (формат —
`haltech.config.example.json`; приоритет: флаги CLI > конфиг). Сервер живёт
вместе с сессией клиента: сессия закончилась — сервер вышел, кабель свободен.
The cable is also released on its own after an idle period (default 60 s,
`--idle-release`, 0 = never): NSP can take the port meanwhile; the next
cable-touching read reconnects, and the snapshot keeps answering from RAM.
The cable address does not need pinning either: `--com`/`--serial` are
optional. Unpinned, the first hardware call probes the environment (COM
ports for a Haltech identity answer; the FTDI VID/PID table for D2XX) and
caches the winner into the process config — the NSP remembered-port habit,
scoped to one server run.

Регистрация в `opencode.json` — серверы лежат в `mcp.servers` (type `local`):

```json
{ "mcp": { "servers": { "haltech": { "type": "local", "protocol": "legacy",
    "command": ["D:\\...\\HaltechRead.Mcp.exe", "--transport", "vcp"] } } } }
```

`protocol: "legacy"` — the server speaks revision 2025-03-26; it tells
OpenCode to skip the 2026-07-28 discovery probe (one less round-trip and no
probe process per start).

Полная матрица клиентов (OpenCode / Codex / Claude Code / stdio-only) —
`docs/mcp-clients.txt`; companion-скилл — `skills/Haltech_MCP/`.

Раньше всё это умещало в одно окно WPF-приложение `HaltechRead.App` — оно было
обвязкой проверки и **удалено в Фазе 4**: те же возможности доступны через
тулзы и CLI-флаги (`--list`, `--dump`, `--selftest`, `--print-tools`).

**Кабель эксклюзивен**: один процесс — один владелец. Пока сервер держит кабель,
NSP его не увидит; для работы в NSP — тулза `cable release` (процесс и его снимок
живут, шина-зависимые тулзы вежливо отвечают `cable is released for NSP`), потом
`cable connect` (NSP к этому моменту лучше закрыть).

Релизная сборка — self-contained win-x64:
`dotnet publish src\HaltechRead.Mcp -c Release -r win-x64 --self-contained`.

## Инструменты (все — только чтение)

| инструмент | что делает |
|---|---|
| `status` | identity ЭБУ (fw/product/serial), `serverVersion` ответившей сборки, сводка каталога, возраст снимка; подключается при первом вызове; reports `cableAddress` (which physical cable answers) |
| `refresh` | стягивает образы calib (cmd 33, 32 КБ) + live (cmd 35, 367 КБ) и пересобирает снимок; все читающие тулзы потом работают по RAM без шины |
| `channels` | список живых (global) каналов с декодом; фильтры `query`/`menu`/`limit` |
| `live` | значения конкретных каналов по `ids`/`names` (сырец + инженерное + единица + enum-подпись) |
| `maps` | `action=list` — все 1596 таблиц; `action=read` — ячейки таблицы (slice→row→col, порядок [UNVERIFIED S3]) |
| `params` | поиск по каталогу настроек (read-only взгляд; значения — если есть снимок) |
| `dtcs` | активные коды (`DTC_ERRORS`, u16×28 @45920 live) + ненулевые `DTC_Severity` + индекс 762 определений; семантика [UNVERIFIED S4] |
| `log` | raw-дампы памяти логгера (cmd 40, write-disabled); декодер формата — отдельная офлайн-задача |
| `cable` | `status` \| `release` (отдать порт NSP, MCP живёт) \| `connect` (забрать обратно) |
| `logger` | стрип-чарт-запись (Фаза 2): `start` (`ids`/`names`, `periodMs`, `csv`, `rules`), `stop`, `status`, `stats` (min/max/avg/last+крайние по времени), `events`. Каждый тик — полный `refresh`, декод выбранных каналов, строка CSV (`logs/record-<ts>.csv`) и очередь событий по правилам below/above/rising; при освобождённом кабеле аккуратно останавливается |

Порядок работы агента: `status` → `refresh` → `live`/`maps`/... Снимок протухает по
`StaleSeconds` (конфиг), но повторно не стягивается сам — `refresh` явный, чтобы агент
не нагружал шину незаметно.

## Тесты

- `HaltechRead.Tests` (43): `ProtocolTests` (FrameTests/IdentityTests/DecoderTests/
  UnitScaleTests) — фрейминг/CRC/NAK, identity, декодер, шкалы единиц (+ обратное
  преобразование `Inverse`); `SessionTests` — сессия поверх `ReplayLink` +
  интеграция с real-каталогом; `ToolDispatcherTests` — e2e фикстуры-дампы → тулзы,
  включая сценарий `cable release → refresh-isError → connect`; `AnalyticsTests` —
  статистика, below/above с гистерезисом и мин. длительностью, rising-лэтч;
  `SentinelTests` — сентинелы wideband/температуры ЭБУ (исключение из статистики,
  CSV и событий); `LoggerTests` — полный конвейер `ChannelLogger` поверх
  `simulate`-транспорта (сэмплы/статистика/события/CSV/кольцевой буфер +
  остановка при освобождении кабеля). Все зелёные без кабеля.
- Python-e2e-скрипты GUI-эпохи (`e2e_replay.py`, `gui_smoke.py`, `logger_e2e.py`)
  удалены вместе с GUI в Фазе 4; их сценарии покрыты `ToolDispatcherTests` +
  `LoggerTests` (те же фикстуры, тот же `ToolDispatcher`).
- Режим `--dump` напилит настоящие дампы в `logs/`, они ложатся в тот же
  `ReplayLink` без изменений.

## Что показал визит к машине (сверяем по `03`, 2026-10-26)

- ✅ target byte = 0x00, handshake, identity (fw 3.13.4.0, product 8, variant 3, proto 255);
- ✅ регион addr<32768 = cmd 33 — там и калибровка, и **все живые выходы**; cmd 35 статичен
  при KOER (переключено в `EcuSnapshot.PickImage`, каталоге, тестах);
- ✅ big-endian, шкалы Temperature (децикельвины) и BatteryVoltage (мВ);
- ✅ тайминги refresh: cmd 33 ≈ 0.1 с, cmd 35 = 1.59 с по VCP;
- ⏳ порядок ячеек таблиц и оси, полный сверочный проход шкал UnitType против экрана NSP
  (T9); структура DTC-состояний (cmd 37 — кандидат); cmd 40 (журнал) не дампили.
