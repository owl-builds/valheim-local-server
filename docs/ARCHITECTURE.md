# ARCHITECTURE - контракты, пути и зафиксированные решения ValheimServerTools

Компактный справочник для навигации по контрактам, путям и зафиксированным решениям проекта.

## 1. Стек и пути

| Компонент | Версия / значение | Путь / заметка |
| --- | --- | --- |
| Valheim Dedicated Server | `1.0.32` (network version `42`) | `c:\program files (x86)\steam\steamapps\common\Valheim dedicated server` |
| Doorstop | `4.6.0.0` (`winhttp.dll`) | `doorstop_config.ini` в папке сервера |
| BepInExPack Valheim | `5.4.2360` (`BepInEx.dll 5.4.23.6`) | `.\server_bepinex` |
| Gale Mod Manager | `1.24.0` | `%APPDATA%\com.kesomannen.gale\data.sqlite3` (таблица профилей/модов с колонкой `mods`) |
| Бэкенды каталогов модов | Thunderstore + Hexium | Кэш категорий: `.cache\thunderstore_valheim_categories.json`, `.cache\hexium_valheim_categories.json` |
| Профиль Gale | `ValheimServer` | `%APPDATA%\com.kesomannen.gale\valheim\profiles\valheim\profiles\ValheimServer` |
| Мир (формат чанков 1.0) | `worlds_local\<WorldName>\` | `_main.<N>.fwl2`, `_main.<N>.db2`, `_main.<N>.chunks`, `_main.<N>.ok`, `*.chunk` |
| Панель управления | `ValheimServerPanel.exe` | `.NET 8.0-windows` (`WPF + WinForms`), один файл в корне (`v2.3.1`) |
| Серверный плагин-мост | `ValheimPanelBridge 1.4.2` | `.NET Framework 4.7.2`, `LangVersion 7.3`, GUID `com.valheimservertools.panelbridge` |
| Сеть | ZeroTier + LAN, строго без `-crossplay` | Игровой UDP `2456`, Steam query UDP `2457` (правила брандмауэра UDP `2456-2458`) |

Примечание по `sync_mods.ps1`: `data.sqlite3` читается через системную `winsqlite3.dll` с фолбэк-снапшотом при блокировке открытым Gale. Для `config\*.cfg` сохраняются более свежие локальные правки из GUI-редактора.

## 2. JSON-схемы

### `server_config.json` (актуальные поля)

| Поле | Тип | По умолчанию / пример |
| --- | --- | --- |
| `ServerDir` | `string` | путь к `Valheim dedicated server` |
| `GaleProfileDir` | `string` | путь к профилю Gale `ValheimServer` |
| `ServerName` | `string` | `"Наш сервер Valheim"` |
| `WorldName` | `string` | `"MyWorld"` |
| `Port` | `int` | `2456` |
| `Password` | `string` | `"changeme"` |
| `Public` | `int` | `0` (или `1`) |
| `ExtraArgs` | `string` | `""` |
| `AutoRestart` | `bool` | `true` |
| `BackupIntervalMinutes` | `int` | `60` |
| `BackupMaxKeep` | `int` | `15` |
| `BackupOnStart` | `bool` | `true` |
| `BackupOnStop` | `bool` | `true` |
| `ForceClientOnlyMods` | `string[]` | 24 клиентских пакета (`FirstPersonMode`, `Build_Camera_Custom_Hammers_Edition`, `Extra_Snap_Points_Made_Easy`, `ConfigurationManager`, `StartupAccelerator`, `Zen_ModLib`, `Instantly_Destroy_Boats_And_Carts`, `QuickPing`, `ComfyAutoRepair`, `Pinnacle`, `Ore_Support`, `NoRainDamage`, `ContentsWithin`, `VNEI`, `HUDCompass`, `QuietPortals`, `RequipMe`, `StopChoppyAudio`, `SeatedCapeFix`, `DodgeShortcut`, `ValheimSkipIntro`, `BetterSplitDialog`, `ShieldMeBruh`, `ZenUseItem`) |
| `AutoSyncGale` | `bool` | `true` |
| `InspectorCollapsed` | `bool` | `false` |
| `CpuThreadMode` | `string` | `"auto"` (`auto` / `reserve2` / `custom`) |
| `CpuThreads` | `int` | `0` |
| `ProcessPriority` | `string` | `"AboveNormal"` |
| `RamBudgetGb` | `int` | `6` |
| `SmartMemoryProtection` | `bool` | `true` |
| `SaveIntervalMinutes` | `int` | `30` |
| `WorldPreset` | `string` | `""` (пусто = как в мире) |
| `ModifierCombat` | `string` | `""` |
| `ModifierDeathPenalty` | `string` | `""` |
| `ModifierResources` | `string` | `""` |
| `ModifierRaids` | `string` | `""` |
| `ModifierPortals` | `string` | `""` |
| `MinPlayersForRaids` | `int` | `2` (минимум живых игроков онлайн для запуска нового случайного рейда) |

### `logs\last_sync_report.json`

| Поле | Тип | Описание |
| --- | --- | --- |
| `timestampUtc` | `string` | Метка времени UTC (ISO-8601) |
| `timestampLocal` | `string` | Локальная метка времени `yyyy-MM-dd HH:mm:ss` |
| `profileDir` | `string` | Исходный каталог профиля Gale |
| `targetDir` | `string` | Целевой каталог `server_bepinex` |
| `bridgePresent` | `bool` | Наличие `_ValheimPanelBridge` на сервере |
| `filesCopied` | `int` | Скопировано файлов |
| `filesUnchanged` | `int` | Без изменений |
| `filesRemoved` | `int` | Удалено лишних файлов |
| `issueCount` | `int` | Число проблем при проверке |
| `internalBridge` | `object` | `{ packageId: string, isInternalBridge: bool, present: bool }` |
| `mods` | `object[]` | Элементы с полями ниже |
| `disabled` | `object[]` | Выключенные в Gale моды |

Элемент массива `mods[]`:
- `displayName`: `string`
- `author`: `string`
- `packageId`: `string`
- `fullName`: `string`
- `version`: `string`
- `source`: `string` (`Thunderstore` / `Hexium` / ...)
- `scope`: `string`
- `serverAction`: `string` (`Installed`, `SkippedClient`, ...)
- `issueMessage`: `string` (непустое при ошибке или предупреждении)
- `hasConfigFile`: `bool`
- `configFileName`: `string`
- `isInternalBridge`: `bool`

## 3. HTTP-контракт `ValheimPanelBridge` v1.4.2

- Адрес: строго `127.0.0.1:24590` (при занятости порта падает на `0`, фактический порт пишется в файл эндпоинта).
- Транспорт: `TcpListener` HTTP/1.1 без `http.sys` / URLACL.
- Файл эндпоинта: `.cache\bridge_endpoint.json` со структурой:
  `{ host, port, token, pid, version, startedUtc }`.
- Авторизация: обязательный заголовок `X-Bridge-Token` (сравнение за постоянное время, иначе `401`).
- Выполнение: все обработчики маршалятся в главный поток Unity через очередь `Update()` (до 32 задач/кадр); таймаут возвращает `503`.
- Тикрейт: считается в `FixedUpdate()` по скользящему окну `1.8 с` (кольцевой буфер `512` сэмплов), база движка `50 Гц`.

| Метод и маршрут | Тело запроса | Таймаут | Основные поля ответа |
| --- | --- | ---: | --- |
| `GET /status` | - | 10 с | `ok`, `bridgeVersion` (`"1.4.0"`), `state`, `worldOpen`, `isSaving`, `prefabGuardTripped`, `missingPrefabsCount`, `missingPluginsCount`, `rescueCardsCount`, `serverName`, `worldName`, `day`, `dayFraction`, `gameTime`, `isDay`, `isNight`, `environment`, `activeEvent`, `tickRate`, `tickTimeMs`, `maxTickTimeMs`, `uptimeSec`, `playerCount`, `maxPlayers`, `players[]`, `valheimVersion` |
| `POST /save` | `{}` или `{"force":true}` | 60 с | `ok`, `worldName`, `saveNumber`, `durationMs`, `forced`, `blockedByPrefabGuard`, `missingPrefabsCount`, `message` (или `error`) |
| `POST /gc` | `{}` | 15 с | `ok`, `durationMs`, `managedBeforeMb`, `managedAfterMb`, `message` (или `error`) |
| `POST /command` | `{"command":"..."}` | 25 с | `ok`, `command`, `output[]` (или `error`) |
| `POST /kick` | `{"target":"..."}` | 10 с | `ok`, `action`, `target`, `output[]` (допустим алиас `player`) |
| `POST /ban` | `{"target":"..."}` | 10 с | `ok`, `action`, `target`, `output[]` |
| `POST /unban` | `{"target":"..."}` | 10 с | `ok`, `action`, `target`, `output[]` |
| `POST /reload-lists` | `{}` | 10 с | `ok`, `message` (перезагрузка `adminlist`/`bannedlist`/`permittedlist`) |
| `GET /prefab-audit` | - | 10 с | `ok`, `guardStatus`, `guardTripped`, `worldName`, `totalPrefabs`, `baselinePrefabs`, `missingPrefabsCount`, `missingPluginsCount`, `missingPlugins[]`, `missingPrefabSamples[]`, `lockFilePath`, `updatedUtc` |
| `POST /prefab-accept` | `{}` | 15 с | Перезапись `.prefab_lock.json` новым эталоном (`OK_ACCEPTED`), сброс `guardTripped`, те же поля + `message` |
| `GET /rescue-cards` | - | 10 с | `ok`, `count`, `totalStored`, `cards[]` (до 20 последних карточек обрывов из `logs\rescue_cards.jsonl`) |
| `GET /chronicle/today` | - | 15 с | `ok`, `bridgeVersion`, `localDate`, `startedAtLocalIso`, `updatedAtUtc`, `worldName`, `serverName`, `gameDayStart`, `gameDayCurrent`, `gameDaysPassed`, `isDay`, `isNight`, `timeOfDay`, `peakOnlineCount`, `peakOnlineLocalTime`, `currentOnlineCount`, `maxPlayers`, `players[]`, `worldCounts`, `baselineCounts`, `deltas`, `raidsCount`, `raidsList[]`, `raidKeys[]`, `totalDeaths`, `deathsByPlayer`, `newBossesDefeated[]`, `newBossKeys[]` |
| `POST /chronicle/rollover` | `{}` | 20 с | `ok`, `rolloverCompleted`, `summary` (финальный снимок суток), `nextLocalDate`, `nextStartedAtLocalIso`; архивирует сутки в `logs\chronicle_history.jsonl` (до 90 строк) и сбрасывает счётчики в `logs\chronicle_live.json` |

### Новые локальные файлы состояния v2.1.0 / v2.2.0 / v2.3.0
- `automation_config.json` (в `.gitignore`) - планировщик, объявления, простые уведомления и секция `DiscordBot` (`DiscordBotEnabled`, `DiscordBotTokenProtected` с DPAPI-шифрованием, `DiscordChannelId`, `DiscordGuildId`, `DiscordControlPanelMessageId`, `DiscordControlPanelChannelId`, `DiscordAutoStartWithServer`, `DiscordBridgeEvents`, `DiscordDailySummaryEnabled`, `DiscordDailySummaryTime`, `DiscordSkipEmptyDailySummary`, `DiscordLastSummaryDate`).
- `logs\chronicle_live.json` - живое состояние суточной летописи (`ChronicleTrackerService`), сохраняется каждые 60 с, при сохранении мира и при остановке сервера.
- `logs\chronicle_history.jsonl` - архив завершённых суток (ротация до 90 последних строк).
- `logs\panel_diag.log` - внутренний диагностический журнал панели (`PanelDiagLog`, авто-ротация в `panel_diag.prev.log` при 512 КБ).
- `web_companion_config.json` (в `.gitignore`) - порт (`8088`), автозапуск с сервером, `Enabled`, PBKDF2-хэш `AdminPinHash`.
- `backups\pinned_backups.json` - список закреплённых от ротации архивов (`fileName`, `reason`, `pinnedUtc`).
- `.cache\gale_snapshots\snapshot_<yyyyMMdd_HHmmss>.json` (`latest.json`, `previous.json`) - снимки Gale для `ModDiffService`.
- `logs\rescue_cards.jsonl` - журнал карточек спас-снимков при обрыве связи (до 50 последних записей).
- `worlds_local\<WorldName>\.prefab_lock.json` - эталон префабов и плагинов `Prefab Wipe Guard`.

Элемент `players[]` в `GET /status`:
`name`, `uid`, `playerId`, `hostName`, `endpoint`, `ping`, `isAdmin`, `isReady`.

## 4. Зафиксированные константы и CLI-флаги Valheim 1.0.32

- Открытие UDP `2456` / готовность сервера в логе: строка `"Opened Steam server"`.
- Поведение `-public 0` на A2S (`UDP 2457`): `ZSteamMatchmaking.RegisterServer` вызывает `SteamGameServer.SetAdvertiseServerActive(true)` только при `-public 1`. При `-public 0` сокет `2457` открыт, но Steam SDK не отвечает на `A2S_INFO`. В `test_server.ps1` для живой проверки A2S временно передаётся `VALHEIM_PUBLIC=1`.
- `-crossplay`: в штатном запуске строго НЕ используется (работаем через ZeroTier/LAN).
- `-saveinterval <sec>`: задаётся как `SaveIntervalMinutes * 60` (при `SaveIntervalMinutes > 0`).
- `-job-worker-count <N>`: добавляется только если `2 <= N < Environment.ProcessorCount` (`auto` -> без флага, `reserve2` -> `max(2, total-2)`, `custom` -> `CpuThreads`).
- `-preset <value>`: `""`, `normal`, `casual`, `easy`, `hard`, `hardcore`, `hammer`.
- `-modifier combat <value>`: `""`, `veryeasy`, `easy`, `default`, `hard`, `veryhard`.
- `-modifier deathpenalty <value>`: `""`, `casual`, `veryeasy`, `easy`, `default`, `hard`, `hardcore`.
- `-modifier resources <value>`: `""`, `muchless` (x0.5), `default` (x1), `more` (x1.5), `muchmore` (x2), `most` (x3).
- `-modifier raids <value>`: `""`, `none`, `less`, `default`, `more`, `muchmore`.
- `-modifier portals <value>`: `""`, `default` (без металлов), `casual` (металлы разрешены), `veryhard` (без порталов).

## 5. Краткий журнал архитектурных изменений

1. **v1 (базовая связка):** `start_server.bat`, `sync_mods.ps1` (SQLite Gale + Thunderstore/Hexium), `backup_world.ps1` (чанк-миры 1.0), `test_server.ps1` (8 этапов), локальный HTTP-мост `ValheimPanelBridge` на `127.0.0.1:24590`.
2. **v2 (редизайн Nordic Obsidian):** единый стиль окна без рамки (`WindowChrome 38px`), палитра `#0B0D10` / `#C99A49`, 5 вкладок (`Консоль`, `Игроки`, `Моды`, `Бэкапы`, `Настройки`) и сворачиваемый правый инспектор.
3. **Надёжность закрытия и трей:** `TrayService` + `SingleInstanceGuard` + гард `ServerManager.CanExitSafely` (блокирует случайное закрытие при активном сервере, сохранении или бэкапе).
4. **Честный тикрейт:** отказ от клиентского термина кадров в секунду в пользу серверного тикрейта (т/с) по `FixedUpdate` `50 Гц` в `ValheimPanelBridge v1.1.0` (`tickRate`, `tickTimeMs`, `maxTickTimeMs`).
5. **Сервисы диагностики и конфигов:** добавлены `DiagnosticsService` (аудит окружения + фильтр шума Unity), `GaleProfileService`, `BepInExConfigParser` и окно `ModConfigEditorWindow`.
6. **Индексная система:** добавлены `tools\update_index.ps1`, `docs\CODE_INDEX.md`, `docs\ARCHITECTURE.md`, `AGENTS.md` и автосрез `logs\diag_snapshot.md`.
7. **Финальная полировка и интеграция v2.0 (Потоки 1-5):**
   - **Поток 1:** `sync_mods.ps1` чистит осиротевшие `.cfg` от `ForceClientOnlyMods`; `config_catalog_ru.json` покрывает `2322` параметра 17 модов (`50` закреплённых, `63` рекомендации, `0` пропусков); переработаны `BepInExConfigParser` и `ModConfigEditorWindow`.
   - **Поток 2:** добавлены `AiAssistantService`/`AiAssistantWindow` (Gemini / OpenAI / OpenRouter / Ollama, ключи DPAPI), `OnboardingService`/`OnboardingOverlay`, `AutoUpdateService` (GitHub Releases + SHA-256), `HelpCenterWindow` и база знаний `help_knowledge_ru.json`.
   - **Поток 3:** добавлены `WebhookNotificationService` (Discord/Telegram, DPAPI), `SchedulerService` (рестарты, автостоп, объявления, `automation_config.json`), `ClientPackExporter`/`ShareServerDialog` (карточка и ZIP-пакет), `WorldAndNetworkDoctorService` и `AutomationAndDoctorView`.
   - **Поток 4:** собран структурированный русскоязычный каталог `data\curated_mods_catalog_ru.json` (193 проверенных мода Valheim 1.0.32).
   - **Поток 5 (интегратор):** полная сшивка в `MainWindow`, 6 разделов сайдбара, шапка с кнопками ИИ/Справки/обновления, 0 `BindingErrors`, 0 скроллбаров в Настройках, `8/8 PASS` живого `test_server.ps1`, `12` финальных скриншотов в `logs\release_previews\` и чистый релиз `v2.0`.
8. **Релиз v2.1.0 (Потоки v2.1-1..4):**
   - **Поток v2.1-1:** `ValheimPanelBridge v1.2.0` (`PrefabGuardService` [A-01], `RescueSaveService` [A-05], `POST /save` с `force`, `GET /prefab-audit`, `POST /prefab-accept`, `GET /rescue-cards`) и закрепление бэкапов в `backup_world.ps1` (`-Action Pin`, `backups\pinned_backups.json`).
   - **Поток v2.1-2:** `HostFortressService` [B-04] (`SetThreadExecutionState`, `PendingReboot`, Windows Defender), `ZeroTierShieldService` [B-02+B-01] (ловушка `Public`, UAC-фикс, `MTU/LSO`, радар `DIRECT/RELAY`), встроенный `WebCompanionServerManager` + `web_companion_ui\`.
   - **Поток v2.1-3:** `ModDiffService` + `ModDiffWindow` [C-01] (снимки Gale в `sync_mods.ps1` + аудит `[ServerSync]` через `PEReader`), `ClientPreflightGenerator` [B-03] (2-секундный чекер клиента в ZIP), нативный C# `CrashDetectiveService`.
   - **Поток v2.1-4 (интегратор):** органичная сшивка всех модулей в `Nordic Obsidian`, фикс `GET /api/public/status` и `RxPrefabGuard`, чистая вёрстка `ViewMods`/`ViewBackups`, **0 ошибок / 0 предупреждений**, **`9/9 PASS`** на живом Valheim `1.0.32`, `16` превью PNG, дистрибутив `release\ValheimServerTools-v2.1\` и git-тег `v2.1.0`.
9. **Релиз v2.2.0 (полировка UX/RU, умная диагностика ОС, человеческий ModDiff и двусторонний Discord-бот):**
   - **`ValheimPanelBridge v1.3.0`:** добавлен `ChatBridgeService.cs` (Harmony-хук `ZRoutedRpc.RouteRPC` с клонированием `ZPackage` через `GetArray()`, анти-эхо кэш, события `chat`/`player_join`/`player_leave`/`raid_start`/`raid_end`), маршруты `GET /chat/events?sinceId=<N>` и `POST /chat/send`.
   - **Нативный `DiscordBotService` (.NET 8, без внешних NuGet):** `ClientWebSocket` Gateway v10 (`intents = 33281`, heartbeat, reconnect, backoff, детекция `Message Content Intent`), REST v10 (проверка токена/канала, тест, очередь отправки с уважением HTTP `429 Retry-After`), команды `!онлайн`/`!статус`/`!день`/`!помощь` и двусторонний чат. Токен хранится зашифрованным через DPAPI.
   - **Умная диагностика ОС и `PanelDiagLog`:** исправлены `:0.1 -> :0.0` в `WorldAndNetworkDoctorService.cs` (и добавлены `FormatDiskSpaceSummary`/`FormatArchiveSizeMb`), честная проверка выключенного Брандмауэра Windows (`NetworkService` + `ZeroTierShieldService` + `Doctor` + инспектор), честная проверка Защитника Windows (`RealTimeProtectionEnabled` + маркер `N/A: Must be an administrator`), видимый баннер `BannerDoctorResult` в разделе диагностики, ревизия пустых `catch {}` в ключевых сервисах с записью в `logs\panel_diag.log`.
   - **Тотальная полировка UX/RU и `ModDiffWindow`:** убраны дубли кнопки `Пригласить друзей` (одна кнопка в правом инспекторе + компактная кнопка в шапке при свёрнутом инспекторе), переделан `ModDiffWindow` (фикс `-108`, широкие ComboBox, карточка-вердикт, свёрнутые `Expander` для параметров и тех-деталей), чистая Консоль с фильтром технического лога Unity и русскими кнопками-чипсами, расширен список модов в редакторе настроек, убран скролл во вкладке «Расписание и автостоп», `9/9 PASS` на живом Valheim `1.0.32`, `18` превью PNG, дистрибутив `release\ValheimServerTools-v2.2\`, локальный git-тег `v2.2.0`.
10. **Релиз v2.3.0 (Чистый Discord-Пульт с кнопками, Ephemeral Slash-командами и Ежедневной Летописью в 05:00):**
    - **`ValheimPanelBridge v1.4.0`:** удалена пересылка свободного игрового чата (`ChatBridgeService.cs`, хук `ZRoutedRpc.RouteRPC`, `/chat/events`, `/chat/send`). Добавлен `ChronicleTrackerService.cs` (отслеживание онлайна/пика игроков, игровых дней через `EnvMan`, дельты построек/сундуков/порталов/кораблей/посадок через `ZDOMan.m_objectsByID`, рейдов через `RandEventSystem`, надгробий `Player_tombstone` через `ZDOVars.s_ownerName` и `m_onZDODestroyed`, новых боссов `defeated_*` через `ZoneSystem.GetGlobalKeys()`) и маршруты `GET /chronicle/today`, `POST /chronicle/rollover`.
    - **Discord Interactions API v10 (0 внешних NuGet):** `GatewayIntents = 1` (только `GUILDS`, без `Message Content Intent`), приглашение с `scope=bot%20applications.commands&permissions=84992`, регистрация 5 Slash-команд (`/онлайн`, `/статус`, `/день`, `/итоги`, `/вход` с латинским фолбэком при 4xx), закрепляемая карточка "Пульт сервера Valheim" с 5 кнопками (`PATCH` существующего сообщения без дублей), ответы строго Ephemeral (`type = 4`, `flags = 64`), автоматическая постоянная Embed-летопись дня в `05:00` с пропуском пустых суток и защитой от дублей (`DiscordLastSummaryDate`).
    - **UI, проверки и релиз:** переработана вкладка «Уведомления и Discord» (`ScrollNotifications`, 4 кнопки в одну строку, 0 скролла, 5-шаговая инструкция по настройке прав `@everyone`), добавлены `NotificationsNoScrl`, `DiscordSlashCheck`, `DiscordPanelCheck`, `DiscordEphemeralCheck`, `DiscordChronicleCheck` в `--self-test`, `9/9 PASS` на живом Valheim `1.0.32`, `ProblemsCount: 0`, `BindingErrors: 0`, дистрибутив `release\ValheimServerTools-v2.3\`, локальный git-тег `v2.3.0`.
11. **Пакет фиксов сессии (23.12 v2, `ValheimRuCloudBridge v1.3.0`, `ValheimPanelBridge v1.4.2`):**
    - **`ValheimPanelBridge v1.4.2`:** добавлен `RaidGuardService.cs` (блокировка запуска новых случайных рейдов через `RandEventSystem.StartRandomEvent` / `SetRandomEvent`, если живых игроков онлайн меньше `MinPlayersForRaids` из `server_config.json`, по умолчанию `2`; ручные админ-рейды не блокируются).
    - **`ValheimRuCloudBridge v1.3.0`:** добавлены `ExtraSnapsFixPatch.cs` (фикс NRE в `SnapManually` для `Sign`, перебор `[`/`]` в EN и RU раскладке `Х`/`Ъ`, золотые уведомления в центре экрана, шаг сетки `1 м`/`0.5 м`), `MapTableRecipeSharePatch.cs` (ручной merge/чтение открытых материалов, рецептов и станций через отдельный ZDO-ключ `vrcb_shared_known_v1` на столе картографа). В `BuildControlsPatcher.cs`: `Build Camera` спуск перенесён на `C`, `Shift + V` не переключает `AutoPickup`, в режиме стройки `H` не дёргает `HipLantern`. В `UiPatcher.cs`: чистые `KeyHints` без дублей и переносов, пересчёт высоты `PickupBlockedHud`, перевод `Search...` -> `Поиск...`, расширение `AzuHoverStats` и перевод улья/суффиксов времени, перехват захардкоженных описаний `AdvancedTerrainModifiers`, компактное окно `XPortalNetworks`.
    - **Конфиги и портал:** `SleepSkip` (`Percent of players = 100`, `Vote Timeout = 0`), `Seasons` (`15` дней на сезон / `60` дней в году), `ZenRedecorate` (`H`), `XPortalNetworks` (`DefaultPrivatePortal = false`), обновлены `site/data/guides.json`, `site/hotkeys/index.html`, `site/data/changelog.json` и `FALLBACK_DATA` в `site/changelog/index.html`.
