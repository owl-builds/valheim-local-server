# Valheim Local Server

![Valheim 1.0](https://img.shields.io/badge/Valheim-1.0-C99A49?style=for-the-badge)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4?style=for-the-badge&logo=windows11&logoColor=white)
![PolyForm Noncommercial 1.0.0](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-4B5563?style=for-the-badge)
[![GitHub Pages](https://img.shields.io/badge/Site-GitHub%20Pages-22C55E?style=for-the-badge&logo=githubpages&logoColor=white)](https://owl-builds.github.io/valheim-local-server/)

Автономная десктопная панель управления выделенным сервером **Valheim 1.0** на базе **BepInEx + Gale Mod Manager + ZeroTier/LAN** в тёмно-золотой теме **Nordic Obsidian**.

- **Сайт проекта:** https://owl-builds.github.io/valheim-local-server/
- **Скачать релиз v2.3.0:** https://github.com/owl-builds/valheim-local-server/releases/latest
- **Пример Vanilla+ сборки (78 пакетов):** https://owl-builds.github.io/valheim-local-server/modpack/
- **Интерактивная карта клавиш:** https://owl-builds.github.io/valheim-local-server/hotkeys/

---

## О проекте

**Valheim Local Server** заменяет аренду удалённых серверов, ручную правку `.bat`-скриптов и бесконечную пересылку архивов с модами. Всё необходимое для кооперативной игры с друзьями собрано в одном окне:

- **Честный контроль сервера без лишней нагрузки:** выделенный сервер запускается напрямую через Steam Valheim Dedicated Server и локальный HTTP-мост `ValheimPanelBridge` (`127.0.0.1:24590`) с проверкой `X-Bridge-Token`.
- **Один профиль Gale для всех:** панель сама синхронизирует моды из Gale на сервер, отсеивает клиентские плагины и показывает точный список изменений перед запуском.
- **Безопасность мира:** чанк-бэкапы Valheim 1.0, закрепление важных точек сохранения, `prerestore`-страховка и защита префабов мира от исчезновения построек при пропавших модах.
- **Удобство для компании друзей:** приватная сеть ZeroTier, встроенный Веб-пульт для телефона (порт `8088`) и чистый Discord-бот на кнопках с ежедневной летописью.
- **Полная локализация на русский язык:** более 2300 параметров `.cfg` переведены и снабжены подсказками и рекомендациями баланса для Vanilla+.

---

## Скриншоты

| Консоль и тикрейт 50 Гц | Русский редактор настроек модов |
| :---: | :---: |
| ![Консоль и тикрейт 50 Гц](docs/images/01_console.png) | ![Русский редактор настроек модов](docs/images/02_mod_config_ru.png) |
| **Discord-пульт с кнопками и летописью** | **Проверка и диагностика сети и мира** |
| ![Discord-пульт с кнопками и летописью](docs/images/03_discord_bot.png) | ![Проверка и диагностика сети и мира](docs/images/04_doctor_diagnostics.png) |
| **Сравнение изменений модов после обновления в Gale** | **Встроенный Веб-пульт для друзей** |
| ![Сравнение изменений модов после обновления в Gale](docs/images/05_mod_diff.png) | ![Встроенный Веб-пульт для друзей](docs/images/06_web_companion.png) |

---

## Полный список возможностей

- **Управление сервером и честный тикрейт 50 Гц:** запуск, штатное сохранение и остановка, принудительное завершение, автоперезапуск и контроль памяти. Нагрузка симуляции считается строго по серверному циклу `FixedUpdate` (50 Гц): `tickRate`, `tickTimeMs` и `maxTickTimeMs`, без клиентского термина частоты кадров. В правом инспекторе доступны ЦП, ОЗУ, список игроков онлайн, статус ZeroTier/Firewall и сворачиваемая боковая панель.
- **Авто-синк Gale (Thunderstore + Hexium) и защита от конфликтов:** прямое чтение профиля из базы `data.sqlite3` Gale, автоматическая синхронизация серверных модов в `server_bepinex`, отсев клиентских плагинов, защита от конфликтующих пар и окно сравнения изменений (`ModDiffWindow`) после обновлений в Gale.
- **Защита префабов мира (Prefab Wipe Guard):** сервис `PrefabGuardService` внутри плагина-моста проверяет наличие префабов мира перед загрузкой и не позволяет молча удалить модовые постройки и предметы, если нужный мод пропал из сборки.
- **Бэкапы чанк-миров Valheim 1.0:** поддержка формата `worlds_local\<WorldName>\_main.<N>.*` и legacy-архивов, плановое копирование и ротация, закрепление избранных бэкапов от автоочистки и автоматическая `prerestore`-страховка перед каждым восстановлением.
- **Русский редактор `.cfg`:** визуальный редактор `ModConfigEditorWindow` с каталогом `config_catalog_ru.json` (более 2300 параметров с русскими названиями, описаниями и рекомендациями баланса) и сводным разделом ключевых параметров сборки.
- **ZeroTier-щит, проверка портов и встроенный Веб-пульт для друзей:** диагностика сети и портов UDP `2456-2458`, правила брандмауэра (`ZeroTierShieldService`, `HostFortressService`) и встроенный веб-пульт для браузера/телефона на порту `8088` с защитой админских действий через PBKDF2-PIN.
- **Чистый Discord-бот на кнопках (Interactions API v10):** работает без привилегированного `Message Content Intent`. Содержит 5 Slash-команд, интерактивные кнопки управления, исчезающие (`Ephemeral`) ответы с приватной информацией и автоматическую ежедневную летопись мира в `05:00` (`ChronicleTrackerService`).
- **ИИ-помощник и детектив падений:** встроенное окно `AiAssistantWindow` с поддержкой Gemini, OpenAI, OpenRouter и локальной Ollama (API-ключи шифруются через Windows DPAPI), а также сервис `CrashDetectiveService` для разбора ошибок и причин аварийного завершения.
- **Безопасное автообновление через GitHub Releases:** проверка новых релизов в `AutoUpdateService`, валидация контрольной суммы `SHA-256` перед установкой и сохранение пользовательских конфигов, миров и бэкапов.
- **Надёжность работы в фоне:** значок в системном трее (`TrayService`), защита от повторного запуска (`SingleInstanceGuard`) и гард безопасного выхода `ServerManager.CanExitSafely` (блокирует случайное закрытие при активном сервере, сохранении или бэкапе).

---

## Пошаговая установка с нуля на чистый ПК

### Требования

- **ОС:** Windows 10 / 11 x64.
- **Steam и Valheim Dedicated Server** (устанавливается бесплатно из библиотеки Steam -> раздел «Инструменты»).
- **Gale Mod Manager** (менеджер модов с профилями Valheim).
- **ZeroTier One** (бесплатный клиент для приватной локальной сети между друзьями).
- **.NET 8 SDK** - нужен **только** при сборке из исходников (для готового архива из Releases не требуется).

### Вариант А: готовый архив (рекомендуется)

1. Скачайте `ValheimLocalServer-v2.3.0-win-x64.zip` и `SHA256SUMS.txt` со страницы [GitHub Releases](https://github.com/owl-builds/valheim-local-server/releases/latest).
2. Проверьте целостность архива в PowerShell:
   ```powershell
   Get-FileHash .\ValheimLocalServer-v2.3.0-win-x64.zip -Algorithm SHA256
   Get-Content .\SHA256SUMS.txt
   ```
   Хеш должен полностью совпадать со строкой в `SHA256SUMS.txt`.
3. Распакуйте архив в удобную папку без кириллицы и без системной защиты (например, `C:\Games\ValheimLocalServer`).
4. Запустите `ValheimServerPanel.exe`.

### Вариант Б: сборка из исходников

```powershell
git clone https://github.com/owl-builds/valheim-local-server.git
cd valheim-local-server
.\build_all.ps1
.\ValheimServerPanel.exe
```

Скрипт `build_all.ps1` последовательно собирает иконку, плагин-мост `ValheimPanelBridge.dll` (`net472`) и десктопную панель `ValheimServerPanel.exe` (`net8.0-windows`).

### Первый запуск

1. При первом открытии панель автоматически создаёт рабочий `server_config.json` из шаблона `server_config.template.json` (если локальный файл отсутствует).
2. Панель сама ищет установленный **Steam Valheim Dedicated Server** и доступные профили **Gale Mod Manager**. При необходимости пути можно скорректировать во вкладке **«Настройки»**.
3. Задайте имя сервера, название мира и пароль доступа (штатный режим работы без `-crossplay`, только ZeroTier/LAN).
4. Пройдите встроенный вводный тур `OnboardingOverlay` (подскажет назначение разделов, кнопок бэкапа, синка модов и диагностики).

### Настройка ZeroTier

1. Зарегистрируйтесь в кабинете ZeroTier Central и создайте **приватную** сеть (Private).
2. Скопируйте полученный 16-символьный **Network ID** и подключите свой ПК через клиент ZeroTier One (`Join New Network`).
3. Подтвердите галочку **Auth** напротив своего ПК в панели ZeroTier Central.
4. Передайте друзьям только **Network ID** и подтвердите их устройства в списке участников.
5. Во вкладке диагностики панели проверьте статус ZeroTier-щита и при необходимости разрешите входящие порты UDP `2456-2458` в брандмауэре Windows (штатно для профиля сети ZeroTier).

### Настройка Discord-бота (5 простых шагов)

1. Откройте [Discord Developer Portal](https://discord.com/developers/applications), нажмите **New Application**, перейдите в раздел **Bot** и создайте токен бота (`Reset Token`).
2. Перейдите в **OAuth2 -> URL Generator**, отметьте `bot` и `applications.commands`, выдайте базовые права на отправку сообщений, встраивание ссылок и чтение истории канала, затем пригласите бота на ваш сервер Discord. Привилегированный **Message Content Intent** включать не требуется.
3. В разделе автоматизации панели вставьте **Bot Token** и ID сервера (Guild ID). Токен сохраняется локально в зашифрованном виде через **Windows DPAPI** и никогда не попадает в логи или репозиторий.
4. Выберите текстовый канал для пульта и летописи, затем нажмите кнопку публикации карточки-пульта с кнопками управления (при необходимости зарегистрируйте 5 Slash-команд одной кнопкой).
5. В настройках выбранного канала Discord скройте права на отправку сообщений для роли `@everyone`, чтобы в канале оставалась чистая карточка-пульт и ежедневная летопись дня (публикуется автоматически в `05:00`).

### Подключение друзей по одному коду профиля Gale

1. В панели нажмите кнопку **«Пригласить друзей»** или экспортируйте код профиля в Gale Mod Manager.
2. Отправьте друзьям:
   - **ZeroTier Network ID** (и подтвердите их вход в ZeroTier Central);
   - **код профиля Gale** (импортируется в пару кликов, после чего Gale сам скачает нужные версии модов);
   - **адрес сервера** (ваш ZeroTier IP и порт `2456`) и пароль;
   - ссылку на памятку по установке и списку модов: [`/modpack/`](https://owl-builds.github.io/valheim-local-server/modpack/);
   - ссылку на интерактивную карту клавиш: [`/hotkeys/`](https://owl-builds.github.io/valheim-local-server/hotkeys/).
3. При желании поделитесь ссылкой на встроенный **Веб-пульт** (порт `8088` в сети ZeroTier), чтобы друзья могли смотреть статус мира, онлайн и тикрейт прямо с телефона.

---

## Пример готовой Vanilla+ сборки (78 пакетов)

Для быстрого старта подготовлена выверенная публикация примерной кооперативной сборки **Vanilla+ (78 пакетов)**, сохраняющей атмосферу оригинального Valheim 1.0 с улучшениями качества жизни, интерфейса, строительства и оптимизации:

- **Каталог сборки и памятка по установке:** https://owl-builds.github.io/valheim-local-server/modpack/
- **Интерактивная карта горячих клавиш:** https://owl-builds.github.io/valheim-local-server/hotkeys/

Полный справочник модов для панели также доступен в `data/curated_mods_catalog_ru.json`.

---

## Команды разработки и проверки

| Команда | Назначение |
| --- | --- |
| `.\build_all.ps1` | Сборка иконки, `ValheimPanelBridge.dll` и `ValheimServerPanel.exe` |
| `.\ValheimServerPanel.exe --self-test` | Smoke-тест интерфейса, проверка XAML-привязок и генерация превью |
| `.\sync_mods.ps1` | Синхронизация модов из профиля Gale в `server_bepinex` |
| `.\backup_world.ps1` | Создание, ротация и восстановление бэкапов чанк-мира Valheim 1.0 |
| `.\test_server.ps1` | Сквозной 8-этапный автотест запуска сервера |
| `.\tools\update_index.ps1` | Служебное обновление локального индекса и среза диагностики |

---

## Структура репозитория и архитектура

### Публичные каталоги и файлы

```text
valheim-local-server/
├── src/
│   ├── ValheimServerPanel/        # WPF (.NET 8) панель управления (Nordic Obsidian)
│   │   ├── Models/                # DTO и модели конфигурации
│   │   ├── Services/              # Менеджер сервера, Gale, Discord, бэкапы, ИИ, доктор сети
│   │   ├── Styles/                # Палитра и стили Nordic Obsidian
│   │   ├── Views/                 # Окна редактора .cfg, сравнения модов, ИИ, справки, тура
│   │   └── WebCompanion/          # Встроенный веб-пульт (порт 8088, PBKDF2-PIN)
│   ├── ValheimPanelBridge/        # BepInEx плагин-мост (net472, 127.0.0.1:24590)
│   └── ValheimRuCloudBridge/      # Вспомогательный плагин перевода
├── web_companion_ui/              # Статический интерфейс веб-пульта (HTML/CSS/JS)
├── data/
│   └── curated_mods_catalog_ru.json   # Проверенный каталог модов с русскими описаниями
├── docs/
│   ├── ARCHITECTURE.md            # Контракты, JSON-схемы и CLI-флаги
│   └── images/                    # Скриншоты интерфейса для README
├── tools/
│   ├── fetch_mod_catalogs.ps1     # Обновление каталогов модов
│   └── update_index.ps1           # Локальное обновление индекса и диагностики
├── build_all.ps1                  # Единый скрипт сборки моста и панели
├── sync_mods.ps1                  # Синхронизация модов из Gale в server_bepinex
├── backup_world.ps1               # Бэкапы, ротация и восстановление миров Valheim 1.0
├── test_server.ps1                # Автотест 8 этапов
├── start_server.bat               # Быстрый запуск сервера
├── server_config.template.json    # Шаблон конфигурации (без секретов)
├── config_catalog_ru.json         # Русский каталог параметров .cfg (2300+ ключей)
├── help_knowledge_ru.json         # База знаний для встроенного центра справки
└── LICENSE                        # PolyForm Noncommercial License 1.0.0
```

### Схема взаимодействия компонентов

```mermaid
flowchart LR
    Panel["ValheimServerPanel.exe<br/>(WPF / .NET 8)"]
    Bridge["ValheimPanelBridge.dll<br/>(HTTP 127.0.0.1:24590<br/>X-Bridge-Token)"]
    Server["Valheim 1.0<br/>Dedicated Server<br/>(FixedUpdate 50 Гц)"]
    Gale["Gale Mod Manager<br/>(data.sqlite3 + Thunderstore / Hexium)"]
    ZT["ZeroTier One<br/>(UDP 2456-2458)"]
    Discord["Discord Interactions API v10<br/>(кнопки, Slash-команды, летопись 05:00)"]
    Web["Web Companion<br/>(порт 8088, PBKDF2-PIN)"]
    Friends["Друзья<br/>(ПК / телефон)"]

    Panel <-->|"Локальный HTTP + токен"| Bridge
    Bridge <-->|"MainThread / PrefabGuard / RescueSave"| Server
    Gale -->|"sync_mods.ps1 + ModDiff"| Panel
    Server <-->|"Игровой трафик без -crossplay"| ZT
    ZT <--> Friends
    Panel <-->|"DPAPI Token (без Message Content Intent)"| Discord
    Panel --- Web
    Web <-->|"Через ZeroTier"| Friends
```

---

## Лицензия и права

Проект распространяется под лицензией **PolyForm Noncommercial License 1.0.0**:

```text
Copyright (c) 2026 Artem Efimenko (owl-builds)
Required Notice: Copyright (c) 2026 Artem Efimenko (owl-builds)
```

Полный текст лицензии приведён в файле [`LICENSE`](LICENSE) и на официальном сайте https://polyformproject.org/licenses/noncommercial/1.0.0.

- **Разрешено:** бесплатное личное и некоммерческое использование (запуск сервера для себя и друзей, изучение исходного кода, эксперименты и адаптация для личного применения с сохранением уведомления об авторстве).
- **Запрещено без письменного разрешения автора:** любое коммерческое использование, продажа, платный хостинг, монетизация (включая платный доступ или встраивание в коммерческие продукты), а также публикация копий или модифицированных версий под чужим именем.
