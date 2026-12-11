# lumora-launcher

Лаунчер Minecraft **Lumora** на Avalonia (Windows / Linux / macOS).

- Вход через аккаунт Lumora Auth.
- Сам ставит нужную версию Minecraft, Java и лоадер (NeoForge) для сборки сервера.
- Синхронизирует моды и конфиги сборки, сохраняя файлы игрока (ресурспаки, шейдеры, `options.txt`).
- Добавляет серверы сборки в список серверов игры (`servers.dat`), по желанию — автоподключение.
- Запускает игру с authlib-injector, поэтому скины с Lumora Auth видны в игре.
- Настройки в духе Prism Launcher: Java, память, JVM-аргументы, окно, опциональные моды —
  глобально и отдельно для каждой сборки.

![Серверы](docs/screenshots/02-servers.png)

| | |
|---|---|
| ![Вход](docs/screenshots/01-login.png) | ![Установка сборки](docs/screenshots/03-installing.png) |
| ![Опциональные моды](docs/screenshots/04-build-mods.png) | ![Память](docs/screenshots/05-settings-memory.png) |
| ![Скин](docs/screenshots/07-skin.png) | ![Консоль](docs/screenshots/08-console.png) |
| ![Зимняя тема](docs/screenshots/10-servers-winter.png) | |

## Как это работает

1. **Вход** — логин (ник или e-mail) и пароль с сайта Lumora Auth. «Запомнить меня» хранит только токен
   (в Windows — зашифрованным DPAPI), при запуске он обновляется.
2. **Серверы** — список с сервера авторизации, онлайн и пинг — настоящий Server List Ping.
3. **Установка** — [CmlLib.Core](https://github.com/CmlLib/CmlLib.Core) ставит Minecraft и Java от Mojang, затем NeoForge.
   Библиотеки, ассеты и Java общие для всех сборок (`<данные>/shared`), игровая папка у каждой сборки своя
   (`<данные>/instances/<id>`). Файлы сборки качаются по манифесту, проверяются по SHA-1 и кэшируются (`cache/files`).
4. **Синхронизация** при каждом запуске: `mods` — строго как в сборке (лишнее удаляется), `config` — файлы сборки
   обновляются, свои остаются, `options.txt` — только если его нет. Опциональные моды — по выбору игрока.
5. **servers.dat** — серверы сборки ставятся первыми, свои серверы игрока сохраняются.
6. **Запуск** с `-javaagent:authlib-injector.jar=<сервер>/api/yggdrasil` — вход на сервер и скины работают
   без модов. Вывод игры — во вкладке «Консоль».

Демо-режим с выдуманными данными (для работы над интерфейсом): `dotnet run --project src/Lumora.Launcher.App -- --demo`.

## Проверка без интерфейса

```bash
dotnet run --project tools/Lumora.Launcher.Smoke -- --server http://localhost:5080 --login <ник> --password <пароль>
```

С `--join` игра сама заходит на сервер сборки (в админке у сервера должно быть включено «сразу подключаться»)
и закрывается через 20 секунд после входа в мир — так проверяется вход через сервер и скачивание скина.

Входит, ставит первую сборку из списка, запускает игру до главного меню и закрывает её; печатает этапы
установки и лог игры. Папка данных по умолчанию — во временной папке (`--data` чтобы сменить).

## Структура

| Проект | Назначение |
|---|---|
| `src/Lumora.Launcher.App` | UI (Avalonia, MVVM): экраны, тема, демо-сервисы |
| `src/Lumora.Launcher.Core` | Логика: клиент Lumora API, установка и запуск (CmlLib), синхронизация файлов, `servers.dat`, пинг серверов, поиск Java, настройки |
| `tests/Lumora.Launcher.Tests` | Тесты |
| `tools/Lumora.Launcher.Screenshots` | Рендер экранов в PNG без дисплея (для README и проверки вёрстки) |
| `tools/Lumora.Launcher.Smoke` | Сквозная проверка: вход → установка → запуск игры без интерфейса |

Скриншоты обновляются командой:

```bash
dotnet run --project tools/Lumora.Launcher.Screenshots -- docs/screenshots
```

В настройках лаунчера можно включить зимнюю палитру: она добавляет холодные оттенки и неподвижные снежинки к фону.
Обычные тёмная и светлая темы остаются доступны.

Параметр запуска `--data <папка>` (или переменная `LUMORA_HOME`) задаёт папку с настройками — удобно для тестов.

## Сборка

Лаунчер использует `Lumora.Contracts` из репозитория `lumora-auth`, который должен лежать рядом:

```
Minecraft/
├─ lumora-auth/
└─ lumora-launcher/
```

```bash
dotnet build
dotnet test
dotnet run --project src/Lumora.Launcher.App
```

Другой путь к контрактам: `dotnet build -p:LumoraContractsProject=<путь>/Lumora.Contracts.csproj`.

## Релизы и самообновление

Выпуск версии — тег в GitHub:

```bash
git tag v0.2.0
git push origin v0.2.0
```

Workflow `.github/workflows/release.yml` прогоняет тесты, собирает лаунчер для `win-x64`, `linux-x64`, `osx-x64`,
`osx-arm64` (один файл, .NET внутри, установка не нужна) и публикует релиз с архивами
`Lumora-<версия>-<платформа>.zip` и `checksums.txt` (SHA-256). Нужен доступ к репозиторию `lumora-auth` рядом:
по умолчанию `<владелец>/lumora-auth`, иначе переменная `LUMORA_AUTH_REPO`, для приватного — секрет `LUMORA_AUTH_TOKEN`.

Для Windows там же собирается установщик `Lumora-Setup-<версия>-win-x64.exe` (Inno Setup, `build/installer/lumora.iss`).
Он ставит лаунчер без прав администратора в `%LocalAppData%\Programs\Lumora`, создаёт ярлыки в «Пуске» и на рабочем
столе (галочка в установщике) и запись в «Приложениях» для удаления. Игры и настройки остаются в `%AppData%\Lumora`.
Кнопка «Скачать» на сайте для Windows ведёт на установщик, а самообновление по-прежнему берёт zip.
Локально: `ISCC.exe /DAppVersion=0.2.0 /DSourceDir=<папка publish win-x64> build\installer\lumora.iss`.

Лаунчер при запуске (не чаще двух раз в день) спрашивает GitHub о последнем релизе и предлагает обновиться.
Обновление скачивается, проверяется по SHA-256 и подменяет файлы после выхода из лаунчера, затем лаунчер
перезапускается. Репозиторий встраивается при сборке (`-p:LumoraUpdateRepo=owner/name`), его можно сменить в
«Настройки → Лаунчер». Если папка лаунчера защищена от записи, откроется страница релиза.

Локальная сборка архивов: `./build/publish.ps1 -Version 0.2.0 -Repository owner/lumora-launcher`
(Windows) или `build/publish.sh 0.2.0 owner/lumora-launcher` (Linux/macOS), результат — в `artifacts/`.
Сборки для macOS пока без подписи Apple: при первом запуске macOS попросит подтвердить открытие.
