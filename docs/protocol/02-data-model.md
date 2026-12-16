# 02 — Модель данных: каталог каналов/настроек, хранение значений, скейлинг

Все ссылки вида `re\nsp-src\<файл>:<строка>` — на декомпилят NSP.dll **1.48.4**
(SHA-256 `F547783E…DEC7741`, см. `00-overview.md`). Проверено на файле
`C:\ProgramData\Haltech\Nexus\Definitions\Elite1500_3.13.4 - Release.hdef`
(наш ЭБУ: Elite 1500, fw 3.13.4).

## 0. TL;DR — пайплайн «файл → число»

```
Elite1500_3.13.4 - Release.hdef
  └ HEPS-обёртка (AES, ключ M.a() = "1A07CEECFB423FEE6F49402715BC0AE")   A\S.cs
      └ ZIP:
          ├ structure.xml      48 543 324 B, UTF-16 LE — КАТАЛОГ (имена, id, адреса, свойства)
          ├ _data_init.dxml    68 055 B — вложенный ZIP
          │    └ _map          973 473 B (WinZip-AES256, пароль M.A() = "F974C0B7F6C02748249C0722B8BCAD10")
          │                    — XML значений ПО УМОЛЧАНИЮ (дефолтная карта)
          └ package_info.xml   302 B
```

* Каталог = `structure.xml`: `<Framework product="8" variant="3" version="3.13.4 - Release:0">`,
  **13 479** элементов `<S id name addr>` (настройки/каналы), 410 модулей `<M>`,
  5 833 объекта `<O>`, 2 437 узлов `<MenuNode>`.
* Значения берутся **не из файла**, а из ЭБУ: два «образа памяти» в клиенте —
  калибровочный (команда `33`/`f.aX`, база 5120, 32 КБ) и живой/EE (команда `35`/`f.aY`,
  база 131072, 375 808 B). `addr` из каталога = смещение в образе; абсолютный адрес
  в фрейме = `Be(cmd) + addr` (`re\nsp-src\A\E.cs:578`).
* **[HW 2026-10-26] У hdef НЕТ атрибута региона — окно выбирается величиной самого
  `addr`**: `addr < 32768` → окно cmd 33 (там и калибровочные таблицы, и ВСЕ живые
  выходы: RPM@872, BAT_V_mv@204, TPS@11484); `addr ≥ 32768` → окно cmd 35
  (live-настройки/scratch, при KOER статично). Флаг `Global` на окно не влияет.
* Значение = **big-endian целое** 1/2/4 байта (знак — по знаку `Type`). Float в формате нет.
* Единицы/скейл — по `UnitType` из **встроенной** в NSP таблицы (`NSP.UnitConversion.UnitType`),
  а не из `.hdef`.

## 1. Где живёт каталог (главный вопрос предыдущей итерации)

| Вопрос | Ответ |
|---|---|
| Где каталог каналов/настроек для Elite 1500 fw 3.13? | `C:\ProgramData\Haltech\Nexus\Definitions\Elite1500_3.13.4 - Release.hdef`, запись `structure.xml` |
| Скачивается ли с ЭБУ? | Нет. Файл ставится/обновляется NSP (718 файлов, по одному на продукт+прошивку). С ЭБУ читается только firmware/product для **выбора** файла |
| Есть ли каталог в NSP.dll? | Нет, в DLL только код + система единиц + строки |
| Кто грузит | `re\nsp-src\B\BV.cs:337-380` («FrameworkLoader»: `S.a(path, M.a())` → `R.A(stream, "structure.xml", out s, null)`), второй путь — `B\BT.cs:1624,1676` |
| Формат | XML, **UTF-16 LE** (BOM `FF FE`) — не перепутать при парсинге |

Имена записей подтверждены рантайм-инвоком обфусцированных геттеров (тул
`re\nspx`, см. §10): `aGv='_data_init.dxml'`, `aGW='_map'`, `agg='structure.xml'`,
`aGw='MetaData'`, `aGX='Tag'`, `agG='Variant'`.
> Поправка к ранним заметкам: расширение — `_data_init.dxml`, **не** `.dexml`.

Загрузчик `_map`: `re\nsp-src\B\BT.cs:1378` (открыть `_data_init.dxml`) →
`B\BT.cs:1381` (внутри — запись `_map`, с паролем `M.A()`) → `B\BT.cs:1400+` (разбор
`MetaData`: `Tag`, `MD5`, `FileTypeId`, `HDEF_MD5`, `Password`, `Features`, `IsProtected`,
`MaxProfileCount`, `ProfileName_P1`, `ProfileDescription_P1`, `Framework`, `Variant`,
`Version`, `Features`).

Совместимость продукта: `structure.xml` читается и ради атрибутов корня
(`product`, `variant`, `version`, `MinimumSoftwareVersion`) — `B\BT.cs:1637-1641`,
`B\BV.cs:360`. Elite 1500 = `product="8"` (совпадает с байтом product в identity-ответе,
см. `01-transport-framing.md`).

## 2. Схема `structure.xml`

```xml
<Framework product="8" variant="3" version="3.13.4 - Release:0" MinimumSoftwareVersion="1.40.0.0">
  <FrameworkMetaData><Name>Elite 1500 ECU</Name><Description/><Image>HEX(PNG)</Image></FrameworkMetaData>
  <Settings>
      <M name="System"> <S .../> <O .../> </M>      <!-- 410 модулей -->
      <S id="384" name="RPM" addr="872"> <P .../> ... </S>
      <O name="..."> <P name="ObjectId" val="N"/> ... </O>   <!-- спец-объекты -->
  </Settings>
  <MenuTree><MenuNode name="Engine Configuration" style="H1"> ... </MenuNode></MenuTree>  <!-- 2437 узлов -->
</Framework>
```

Частоты тегов в нашем файле: `P` 256 896, `C` 136 023, `Conversion` 21 610,
`S` 13 479, `ConvertFrom` 8 445, `O` 5 833, `CondProperties` 4 754, `MenuNode` 2 437,
`ConvertTo` 1 317, `M` 410.

### 2.1 `<S>` — единица данных (канал или настройка)

Атрибуты (все три обязательны у всех 13 479 элементов):

| атрибут | смысл |
|---|---|
| `id` | глобальный числовой **dataId** (им по нему ищут: `Framework.A(int)`, `Setting.C()` → `DataIdAndAttrId`) |
| `name` | машинное имя (`RPM`, `FUEL_MAP_CORR_TABLE_OUTPUT`, …) |
| `addr` | **смещение в образе памяти** (0…360 872). Для таблиц/настроек может быть > 32 КБ |

Свойства `<P name="…" val="…" type="…"/>` (частоты в Elite 3.13.4):

| `name` | n | значение для нас |
|---|---|---|
| `Type` | 13 486 | размер/знак: `-32` (5642), `8` (5070), `16` (2355), `-16` (398), `-8` (14). **байт = \|Type\|/8, знаковое если Type<0** |
| `LongName` / `ShortName` / `Description` | 13 404 | человекочитаемые имена/тексты — брать в MCP-ответы |
| `_sgid` | 10 010 | id группы настроек; у него же висят атрибуты `_memType="MRAM_EE"` `_memLocType="ADDR"` (в NSP 1.48.4 **не читаются** — в пуле строк есть только `_sgid`, см. §10) |
| `EnableOn` + `<C equ=…>` | 9 996 | условие применимости (UI), read-only можно игнорировать |
| `AccessProperties` | 9 761 | маска доступа: `25` (3485 — почти все живые каналы), `199` (3804), `231` (2142), `195`, `27`… **[UNVERIFIED] семантика битов** — гипотеза: 25 = read-only |
| `MenuName` | 8 721 | имя в дереве меню |
| `Min` / `Max` | 6 141/6 135 | диапазон |
| `UnitType` | 5 150 | id единицы (см. §5). Форма `id="128:UnitType"` = «значение унаследовано от свойства настройки 128» |
| `UserSearchable` | 4 284 | поиск в UI |
| `ListItem_*` | много | перечисления: `val` → `_text` («0 → None»). Готовый словарь для отчётов |
| `Global` | 3 649 | **`true` = живой канал** (3 181 шт., addr 0…46 424) |
| `OutOfRange` | 3 568 | поведение при выходе за диапазон |
| `Dimensions` | 2 605 | `{slice,row,col}`, напр. `{1,1,1}`, `{1,1,8}`, `{8,32,32}` |
| `ObjectId` | 545 | номер объекта в объект-протоколе (`f.Bb=42`) |
| `VisibleDimensions` | 427 | «размерность» для UI (2D-представление 3D) |

Примеры (проверено в `structure.xml`):

| id | name | addr | Type | UnitType | примечание |
|---|---|---|---|---|---|
| 384 | `RPM` | 872 | -32 | 1 (EngineSpeed) | Global=true, Min 0 Max 20000 |
| 1591 | `RPM_DERIVATIVE` | 880 | -32 | 1 | Global=true, −20000…20000 |
| 2544 | `THROTTLE_POSITION` | 2120 | -32 | 2 (Percentage) | куча `ListItem_*` с кодами ошибок (`-2147483617` и т.п.) |
| 2677 | `Data` (Base Fuel Tuning Table Data) | 115 296 | 16 | (наслед.) | `Dimensions {8,32,32}` → 131 072 B |
| 5761 | `DTC_Severity` | 5 368 | 8 | — | внутри `O name="P0003_DTC_DEF"` |

Распределение адресов (Elite 3.13.4):

* `Global=true` (живые каналы): 3 181 шт., addr 0…46 424 — низ диапазона;
* остальное (настройки/таблицы): 10 298 шт., addr 0…360 872;
* «таблицеподобных» (Dimensions ≠ `{1,1,1}`) — 1 596.

### 2.2 Условные выражения `equ` (язык внутри `<C>`, `<Conversion>`)

Переменные вида `s<dataId>s` и `s<dataId>e<r>e<c>s` (координаты ячейки); шаблон
`"s{0}s"` — строка №4231 пула строк, разбор — `re\nsp-src\c\CC.cs:213-268`
(сплит по `e`, до 3 чисел → slice/row/col). Операторы C-подобные:
`?:`, `>>`, `&`, `||`, `==`. Пример из каталога: `( (s1127e3s >> 0) & 3 ) == 0`.
Для read-only-инструмента нужно только для `EnableOn` («применима ли настройка сейчас») —
реализовывать опционально.

### 2.3 `<O>` — спец-объекты и DTC

`<O name="…" >` с `<P name="ObjectId" val="N"/>` — объекты вне адресного пространства
настроек (класс `NSP.SettingsFramework\SpecialObject.cs`, `SettingOrSpecialObject.cs`).
Каталог DTC лежит в модуле `M name="DTC_Codes"`:

```xml
<M name="DTC_Codes"><O name="DTC_LIST"><P name="ObjectId" val="0"/>
  <O name="P0003_DTC_DEF"><P name="ObjectId" val="1"/>
     <P name="DTC_Code" type="string">P0003</P>
     <P name="DTC_Enum" type="string">eDTC_fault_fuel_flow_low</P>
     <P name="Description" …>Fuel Feed Flow Sensor Raw Min</P>
     <P name="DTC_Enabled" type="bool" val="True"/><P name="DTC_SetCount" val="1"/>…
     <S id="5761" name="DTC_Severity" addr="5368"/>   <!-- порог/тяжесть — обычная настройка -->
  </O> …
</O></M>
```

## 3. `_map` — значения по умолчанию (дефолтная карта)

`<Template><MetaData>…</MetaData><Data><P1 id="1502" attrId="0" profile="1">456C6C69746520…</P1>…</Data></Template>`,
9 829 записей. Тело — HEX байтов значения (пример: ProfileDescription → `Elite 1500 Default Map`).
Это «как должно быть по умолчанию», а **не** текущие значения ЭБУ. Для MCP полезно как
baseline для отчёта «что владелец отклонил от дефолта». Имена здесь отсутствуют — только
`id`/`attrId` (связь с каталогом §2).

## 4. Как значения читаются из ЭБУ (runtime)

Два образа памяти в `Framework` (`NSP.SettingsFramework\Framework.cs`):

| образ | поле | размер | команда чтения | base в фрейме |
|---|---|---|---|---|
| живой / EE | `aWK` (`I()`, `Framework.cs:40,795`) | 1 048 576 B | `f.aY` = 35 | 131 072 |
| калибровка | `aWm` (`J()`, `Framework.cs:50,807`) | 32 768 B | `f.aX` = 33 | 5 120 |
| identity | `aWl` | 1 024 B | `f.au` = 0 | 0 |

Флаги актуальности байтов (dirty-массивы `aWk`/`aWN` + чтение «грязных» диапазонов):

* живой образ: `Framework.cs:1943-2018` → `A.A.A(conn, f.aY, offset, len, out bytes)`
  (`Framework.cs:1978`), цикл с бюджетом ≤ 50 мс (`Framework.cs:2092`), счётчики
  «каких страниц» по 1024 B (`Framework.cs:2147`);
* калибровка: `Framework.cs:1856-1898` → `A.A.A(conn, f.aX, offset, len, out bytes)`;
* запись (в наш read-only проект НЕ идёт): `Framework.cs:2067` (`f.aX`), `Framework.cs:2134` (`f.aY`).

Чтение одного значения: `NSP.SettingsFramework\Setting.cs:3421-3425` (по байту) и
`Setting.cs:3522-3524`:

```csharp
global::A.N.A(m_framework.I(), m_byteAddress + P_0, m_numBytesPerCell, m_valuesAreSigned, m_framework.aWR)
```

Декодер байтов: `re\nsp-src\A\N.cs:51-77` — 1/2/4 байта, знаковые/беззнаковые;
при `bigEndian == true` первый байт = старший (`A\N.cs:61-72`).
`Framework.aWR` = флаг `IsBigEndian`, **по умолчанию `true`** (`Framework.cs:68`); секция
`<IsBigEndian val="…"/>` в hdef Elite **отсутствует** → Elite читаем big-endian.
**[HW 2026-10-26] подтверждено:** BE-декод живых каналов бьётся с реальностью
(BAT_V_mv@204 = `00 00 2F A7` = 12199 mV; температуры — децикельвины, см. §5).

Выбор образа раньше связывали с битом `0x10` внутреннего флага свойства
(`Setting.cs:2945 internal bool aJ() → (a(bZ.aYL) & 0x10)`); **на железе 2026-10-26
подтверждено простое правило: окно выбирает сама величина `addr`** — у hdef атрибута
региона нет, а флаг `Global` у живых каналов (`RPM` addr 872, `BAT_V_mv` addr 204)
только помешает: эти каналы лежат в окне cmd 33, а не 35. Практическая стратегия для
MCP осталась прежней и теперь доказана — **читать регионы целиком** (`cmd 33` → 32 КБ,
`cmd 35` → 375 808 B чанками ≤ 16 384) и декодировать из локальных образов; при
`addr < 32768` брать байты из calib-образа, при `addr ≥ 32768` — из live-образа
(реализация: `EcuSnapshot.PickImage`).

Карта регионов Elite (product 8/10) — `re\nsp-src\A\F.cs:330-401`, поле `Bg/BH` —
требования к выравниванию, `BG` — минимальный размер записи (`0` = запись запрещена →
read-only-регион, как у `f.Ba=40`):

| cmd (`f`) | base | размер | max chunk | запись |
|---|---|---|---|---|
| 0 `au` (identity/control) | 0 | — | 2048 | 256 |
| 32 `aw` | 0 | 0 | 0 | 0 |
| 33 `aX` (калибровка) | 5 120 | 32 768 (fw < 3.3.0.2 → 12 288) | 16 384 | 256 |
| 34 `ax` | 65 536 | 16 384 | 16 384 | 256 |
| 35 `aY` (живое/EE) | 131 072 | 375 808 | 16 384 | 256 |
| 36 `ay` | 651 264 | 112 | 16 384 | 256 |
| 37 `aZ` | 651 520 | 1 024 | 16 384 | 256 |
| 38 `az` | 652 544 | 335 | 16 384 | 256 |
| 40 `Ba` (журнал/лог-память) | 0x40000000 | 8 388 608 | 16 384 | **0 = read-only** |
| 42 `Bb` (объекты) | — | — | 16 384 | — |

**[HW 2026-10-26]** таблица подтверждена полностью: все шесть регионов (0/33/34/35/36/
37/38) отдают ровно ожидаемый размер; выравнивание 4 не мешает чтению чанками 16 384.
Содержимое 34/36/37/38 — см. `01` §4.1; живой поток живёт в **33**, не в 35.

## 5. Единицы и скейлинг

* `UnitType` — это `val` свойства `UnitType`; значения = enum
  `re\nsp-src\NSP.UnitConversion\UnitType.cs` (0…120). Важнейшие:
  `0 Raw, 1 EngineSpeed, 2 Percentage, 3 Pressure, 4 Speed, 5 Temperature, 6 AFR,
  7 Voltage, 8 BatteryVoltage, 9 Time_s, 10 Time_ms, 11 Time_us, 12 MassPerCyl,
  13 Angle, 14 Mass, 16 MassOverTime, 17 Ratio, 18 Flow, 22 SM_Steps, 26 Frequency,
  27 AbsPressure, 29 Stoichiometry, 35 AngleIgnSprt2K, 36 AngleOffset10deg,
  37/38/39 Time_s20/10/200For1, 40 Percentage2For1, 43 Time_s100For1, 44 Time_ms1For10,
  46 Time_ms200For1, 48 Time_ms_as_s, 49 RPMx1000, 57…69 PID*, 76 Current, 81 Resistance,
  96 Current_mA_as_A, 102 Hexadecimal, 116 BarToMinorTick, 117 Time_h`.
  Частоты в Elite: `8` (825), `2` (722), `0` (662), `11` (397), `26` (236), `13` (216),
  `96` (169), `48` (151), `5` (150), `3` (148), `1` (144).
* **Таблица скейлов вытащена из NSP.dll** (режим `nspx units`, класс `b.bS`, поле
  `List<bK> aCY`, ленивая инициализация статическим `b()`; сами классы — `B\BK.cs:927`,
  `B\BS.cs:288`): **228 записей на 119 UnitType** (у части типов несколько единиц в
  группе — метрическая/имперская, выбор по `aCx` из `UnitsOptions.txt`). Каждая запись:
  `unit`/`longUnit` (строки), `decimals`, и **кусково-линейная шкала** точек
  `raw → scaled` (класс `bK.A`: `BRX` int, `BRx` double) — инженерное значение =
  линейная интерполяция между соседними точками (`B\BS.cs:2502-2585`).
  Примеры: `EngineSpeed` — 1:1; `Temperature(5)` — raw **2731 = 0 °C, 3731 = 100 °C**
  (децикельвины!); `Time_us(11)` — 1 000 000 = 1 с; `Current_mA_as_A(96)` — 1000 = 1 А;
  `AbsPressure(27)` — 10 = 1 кПа. Все категории с типом `Temperature` (а также `AFR`/
  `Lambda` — проверить) обязаны проходить через эту шкалу, «сырое целое» ≠ показание.
  Полный JSON-дамп: `re\cache\elite1500_3_13_4.json` → секция `units` (генерируется
  экстрактором, в git не входит). **[HW 2026-10-26] шкалы Temperature (децикельвины) и
  BatteryVoltage (мВ) подтверждены на живом ЭБУ** (2993 dK = +26.2 °C — антифриз,
  2910 dK = +17.9 °C — воздух на впуске, 12199 = 12.20 V АКБ — всё совпало с мультиметром
  и здравым смыслом). Полная сверка 10+ шкал с NSP — задача T9.
* Альтернативный источник единиц — секция `<Units><QuantityType val="N"><Unit
  _listItemVal=".." _listItemText=".."/></QuantityType></Units>` (загрузчик
  `B\BV.cs:656-700`). **В hdef Elite 1500 3.13.4 её нет** (проверено поиском по
  `structure.xml`: `QuantityType` — 0 совпадений) → NSP использует встроенную таблицу.
* «Сырое→инженерное» требуется не всегда, но **проверять надо по факту шкалы**: для
  `RPM`/`Voltage` шкала единичная, для температур — смещение и масштаб (см. выше).
  Правило для MCP: любое значение прогонять через шкалу его `UnitType`; отсутствие
  записи в таблице (или единичная шкала) = без пересчёта.
* `<ConvertFrom product="…">` / `<ConvertTo product="…" versionEnd="…">` — **НЕ про
  единицы**: это миграция калибровки между продуктами/версиями прошивок
  (движок — `c\CC.cs:150-345`). Read-only MCP их игнорирует.

## 6. Таблицы (2D/3D карты)

* `Dimensions="{slice,row,col}"` (напр. `{8,32,32}`), `VisibleDimensions` для UI,
  размер ячейки = `|Type|/8`. Пример: `id=2677` `addr=115296` `Type=16`
  `Dimensions {8,32,32}` → `8·32·32·2 = 131 072` байт, лежат подряд в живом/EE-образе.
* Оси — **отдельные** `<S>` (классы `Table.cs`, `TableAxis.cs`, `AxisType.cs`,
  `AxisBehaviour.cs` в `NSP.SettingsFramework`); связь «таблица → её оси» ищется по
  `LongName`/`MenuName` и соседству `id` **[UNVERIFIED — уточнить по Table.cs при
  реализации ридера карт]**.
* Порядок обхода ячеек: `slice → row → col` (см. тройные циклы `c\CC.cs:303-336`
  и следующие; `Setting.B(col,row,slice)`).
* Чтение: тем же `cmd 35`, чанками ≤ 16 384, затем склейка в `raw[cell]`.

## 7. DTC — путь к активным кодам

* Справочник (код ↔ описание ↔ `ObjectId`) — §2.3.
* `NSP.SettingsFramework\DTCErrors.cs`: `ErrorIndexToCodeMap`,
  `SeverityArrayDataId`, `ModeArrayDataId`, `int[] aZs` — т.е. активные коды/режимы
  NSP берёт из **массивов-настроек по dataId** (значения читаются из образов §4), а
  индекс→код — из справочника.
* Второй возможный путь — объект-протокол `f.Bb=42` по `ObjectId` (подкоманды 1/2/3/6,
  см. `01-transport-framing.md`). **[UNVERIFIED]** какой путь актуален для Elite 3.13 —
  проверить на машине (§11.6).

## 8. Живые данные (уточнение к `01-transport-framing.md`)

* **[HW 2026-10-26] Живые значения — в окне cmd 33, а не 35.** Ключевые каналы и их
  значения, декодированные из дампа cmd 33 при KOER (зажигание вкл., двигатель глухо):
  `BAT_V_mv@204` = 12 199 mV, `RPM@872` = 0, `THROTTLE_POSITION@11484` = 27 (= 2.7 %),
  `VALUE@12336` (IAT, id 228) = 2910 dK = +17.9 °C, `VALUE@12348` (CLT, id 229) =
  2993 dK = +26.2 °C, `CALC_AIR_TEMPERATURE@320` = 2934 dK. За 12-минутную сессию в
  окне 33 изменились 149 байт (VREF@8: 4875→4860 и т.п. АЦШ-шум) — окно живое.
* Окно cmd 35 при KOER **статично** (34 полных чтения за 12 мин — байт в байт): это
  scratch/настройки, а не телеметрия. «Живой» 35-регион только в том смысле, что там
  живут live-настройки с addr ≥ 32768.
* Модель строго pull: клиент читает регионы диапазонами;
  цикл обновления ограничен 50 мс (`Framework.cs:2092`), кэш-страницы по 1024 B
  (`Framework.cs:2147`). ЭБУ ничего не пушит сам; команды «начать поток» в NSP нет.
* Список «что показывать в живую» = `Global=true` (3 181 канал). **Окно выбирается по
  addr**: подавляющее большинство Global-каналов (addr < 32768) обновляется одним
  чтением окна cmd 33 (32 КБ, 2 кадра ≈ 0.1 с), остальные — страница 32…48 КБ окна
  cmd 35. Для MCP: `channels --filter global`.
* `f.Ba=40` (0x40000000, 8 МБ) — **не** живые каналы, а память журнала/осциллографа
  (80-байтные заголовки, `'HALTECH0/1'`); для него `BG=0` — физически read-only
  (`A\F.cs:393`), что идеально совпадает с нашей политикой.

## 9. Класс-мапа (дополнение к `01-transport-framing.md`)

| обфуск. | роль | ссылка |
|---|---|---|
| `A.N` | байты ↔ целое (1/2/4, знак, endian), плюс лог/даты | `A\N.cs:40-147` |
| `NSP.SettingsFramework.Framework` | каталог + 3 образа памяти + поиск по dataId | `Framework.cs:30-80, 795-815, 1689-2164` |
| `bV` (в `B\BV.cs`) | FrameworkLoader: HEPS→zip→`structure.xml`, опц. секции `Units`/`ProdGroup` | `B\BV.cs:283-380, 656-700` |
| `BT` (в `B\BT.cs`) | загрузчик `_map`/`MetaData` (дефолты, профили, MD5) | `B\BT.cs:1357-1690` |
| `bK`/`bS` (в `B\BK.cs`, `B\BS.cs`) | система единиц: `UnitType`, `UnitsGroup`, десятичные знаки, таблица пересчётов | `B\BK.cs:964-1010`, `B\BS.cs:1100-1200` |
| `Cc` (в `c\CC.cs`) | движок `ConvertFrom/ConvertTo` (миграция калибровки), разбор `s<id>e..<s>` | `c\CC.cs:150-345` |
| `NSP.SettingsFramework.Setting` | настройка: `id/addr/bytes/signed`, чтение из образа, `ListItem`-словари | `Setting.cs:257-275, 2904-2960, 3421-3530` |
| `SpecialObject`, `SettingOrSpecialObject`, `DTCErrors` | `<O>`-объекты, DTC-панель | `SpecialObject.cs`, `DTCErrors.cs` |

## 10. Пул строк NSP (полезно при RE)

Обфускатор хранит строки в блобе `_4` + геттеры `_5[i] ?? _6(i, off, len)`;
статически прочитать нельзя (инициализация в рантайме) — только инвоком. Полный дамп
6 371 строк: tsv-дамп (режим `nspx allstrings`; сам файл удалён при чистке
2026-12-16, пересоздаётся той же командой). Примеры:
№4231 `s{0}s`, №3684 `_sgid`, №3511 `_listItemVal`, №3507 `QuantityType`,
№3393 `structure.xml`, №3371 `_data_init.dxml`, №3372 `_map`, №3504 `IsBigEndian`.
Атрибутов `_memType`/`_memLocType` в пуле **нет** → NSP 1.48.4 их не читает.

## 11. Чек-лист проверки на железе (модель данных)

> Единый актуальный чек-лист визита — `03-hardware-session.md` (этот список — его
> детальная часть по модели данных).
> **Итог визита 2026-10-26: пункты 1, 2, 3, 5, 8 закрыты; 6 и 7 — частично; 4 — T9.**

1. ✅ `au` → identity: fw `3.13.4.0`, product `8`, variant 3, proto 255, s/n 150900613055;
   hdef `Elite1500_3.13.4` выбран верно.
2. ✅ …но RPM читается не из `cmd 35`, а из окна `cmd 33` (addr 872 → кадр 0x1400+872):
   KOER-значение 0 RPM, BE int32 подтверждён динамикой канала VREF.
3. ✅ Регионы разведены: **живые выходы — только cmd 33** (окно 0x1400), cmd 35 — статичный
   при KOER scratch/настройки (34 идентичных чтения). Гипотеза «живое в 35» была неверна.
4. ⏳ id=2677 (`Base Fuel Tuning Table Data`, addr 115 296, 8×32×32 u16) — дамп есть
   (в `logs/dump_cmd35.bin`), сверка картинки с NSP не делана → **T9**.
5. ✅ Big-endian подтверждён (BAT 12199 mV, температуры dK, дельты байт в трафик-логе).
6. 🔶 DTC: каталог ошибок извлечён; кандидат носителя активных кодов — 16-байтная
   таблица в cmd 37 (дампы совпадают, активных кодов при KOER нет). Сверка с NSP — потом.
7. 🔶 Шкалы: Temperature(dK)/BatteryVoltage(mV) подтверждены; сверка остальных
   10+ UnitType со скрином NSP → **T9**.
8. ✅ Полные дампы 0/33/34/35/36/37/38 ×2 + identity + 28 МБ raw-трафика — в `logs/`
   (gitignore); на них уже гоняются replay-тесты (40/40).

## 12. Артефакты и тулзы

* `tools/extract_nsp_catalog.py` (in git) — offline extractor `.hdef` → normalized
  catalog JSON (settings+objects+units). The catalog is derived from the proprietary
  `.hdef` — extracted by NSP's own code (the nspx helper loads NSP.dll and calls its
  classes) — and ships in the repo at `re/cache/` so a fresh clone runs without NSP;
  regenerate locally when the definition changes:
  `python tools/extract_nsp_catalog.py --hdef "C:\ProgramData\Haltech\Nexus\Definitions\Elite1500_3.13.4 - Release.hdef" --out re/cache/elite1500_3_13_4.json`
* `re\nspx\` — x86-консолька (перенесена из `re\scratch` при чистке 2026-12-16; режимы: `strings`, `allstrings [out.tsv]`,
  `catalog <in.hdef> <out.xml>` (structure.xml), `dump <in.hdef> <out.xml>` (_map),
  `layer1`, `raw`, `units` (JSON-дамп таблицы 228 шкал `b.bS.aCY`));
  зовёт собственные классы NSP (`A.S` — HEPS, `A.R` — zip/AES), поэтому криптограммить
  формат не приходится.
* `re\cache\xml\*.structure.xml` — извлечённый каталог Elite 1500 3.13.4 (UTF-16).
* `re\scratch\hdef_contents\_map` — дефолтные значения (удалено при чистке
  2026-12-16; дефолты дублируются в каталоге-JSON).
* `re\scratch\nsp_strings.tsv` — пул строк NSP (удалён при чистке 2026-12-16;
  пересоздаётся `nspx allstrings`).
* `re\scratch\{census,detail,analyze_structure,open_layer1}.py` — анализаторы
  (удалены при чистке 2026-12-16 — одноразовые скрипты разового RE).
