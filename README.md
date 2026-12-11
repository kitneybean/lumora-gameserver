# lumora-gameserver

## Lumora Agent — управление сервером из админки (рекомендуется)

На машину ставится только агент; дальше всё делается на сайте: установка NeoForge и сборки, запуск и остановка,
консоль, игроки, файлы настроек, бэкапы мира и расписания перезапусков.

1. В админке сайта: **Агенты → Добавить агента**. Сайт покажет команду с одноразовым токеном (действует 30 минут).
2. Выполните её на Linux-сервере (нужны systemd, curl, tar):

   ```bash
   curl -fsSL https://mc.example.com/agent/install.sh | sudo bash -s -- --token lmj_...
   ```

   Скрипт скачивает агента из релизов этого репозитория (проверяет SHA-256 и GitHub artifact attestation), создаёт пользователя `lumora`,
   папки `/opt/lumora-agent` (программа), `/var/lib/lumora-agent` (Java, серверы, бэкапы), `/etc/lumora-agent/agent.json`
   (ключ агента, права 640) и службу `lumora-agent`.
3. В админке: **Серверы → сервер → Управление** — выберите агента, примите EULA Minecraft, нажмите «Установить», затем «Запустить».

Windows Server x64 тоже поддерживается. В **Агенты → Добавить агента** выберите Windows Server и выполните выданную команду в PowerShell от имени администратора. Установщик создаёт службу `LumoraAgent`, хранит конфигурацию в `%ProgramData%\LumoraAgent` и проверяет SHA-256 и GitHub provenance пакета. На хосте нужен GitHub CLI `gh` с поддержкой `attestation`; вход в GitHub не требуется. Используйте команду из панели, чтобы одноразовый токен не попал в документацию или общий скрипт.

Для удалённого обновления Windows-агент должен работать как служба `LumoraAgent`. Панель отправляет запрос на текущий stable-релиз; агент проверяет checksum и provenance, сохраняет предыдущий бинарник и откатывает его, если новая версия не переподключилась. Журнал задачи: `%ProgramData%\LumoraAgent\update-vX.Y.Z.log`. Проверку установки и отката сначала выполняйте на изолированном Windows-хосте.

Безопасность:
- агент сам подключается к сайту по WebSocket (`wss://<сайт>/agent/hub`), входящие порты не нужны (кроме порта игры);
- ключ агента хранится на сайте только как SHA-256 и отзывается в админке одним кликом;
- агент выполняет только типизированные команды (запуск, остановка, консоль Minecraft, текстовые файлы в папке сервера,
  бэкапы) — произвольных команд оболочки нет;
- служба работает от непривилегированного пользователя с `ProtectSystem=strict`; sudo разрешает только root-owned request wrapper. Из него запускается отдельный root-only worker, который принимает лишь latest stable релиз и проверяет его provenance.
- изолированные тестовые процессы на Linux ограничиваются дочерними cgroup v2: CPU до 2 ядер, память JVM heap + 768 МБ (heap не выше 2 ГБ), `pids.max=512`, swap отключён. Для этого systemd unit делегирует только `cpu`, `memory` и `pids`; на неподдерживаемом или не настроенном хосте тестовый запуск завершится явной ошибкой, production серверы не затрагиваются.
- агент раз в минуту проверяет размер каталога теста, при достижении 10 ГиБ штатно останавливает сервер и запрещает повторный запуск до очистки/удаления. Это программный предохранитель с периодическим замером, не жёсткая filesystem quota; она и автоматический TTL ещё не настроены.

Журнал агента: `journalctl -u lumora-agent -f`. Удаление: `systemctl disable --now lumora-agent`, затем удалить
`/opt/lumora-agent`, `/etc/lumora-agent`, `/var/lib/lumora-agent` (там миры и бэкапы!).

Существующим установкам для подготовки cgroup delegation требуется обновить systemd drop-in через bootstrap
администратора сайта (`/agent/updater-bootstrap.sh`), а затем установить версию агента с поддержкой лимитов.
После этого проверьте тестовый запуск и `systemd-cgls`; обновление агента публикуется только отдельно одобренным релизом.

Выпуск новой версии агента: тег `v*` в этом репозитории (GitHub Actions соберёт linux-x64, linux-arm64, win-x64).

Для ранее установленных Linux-агентов откройте «Админка → Агенты → Одноразово подключить updater» и выполните команду от root на нужной машине. Она проверит текущий attested пакет, добавит ограниченный root helper и обновит агент; последующие обновления можно запрашивать из панели. На сервере нужны `gh` и `python3`.

## Ручная установка скриптами
Скрипты и конфиги для NeoForge-сервера Minecraft 1.21.1, подключённого к **Lumora Auth**.

Игроки проходят проверку через Lumora Auth (Yggdrasil API) с помощью
[authlib-injector](https://github.com/yushijinhun/authlib-injector), поэтому:

- `online-mode=true` — сервер проверяет сессии, но не у Mojang, а у Lumora Auth;
- скины игроков берутся с Lumora Auth и видны всем без дополнительных модов;
- `enforce-secure-profile=false` — Lumora не выдаёт сертификаты подписи чата.

## Требования

- Java 21 (`java -version`)
- Запущенный Lumora Auth, доступный с этой машины

## Установка

Windows:

```powershell
./install.ps1 -NeoForgeVersion 21.1.77 -AuthUrl https://auth.example.com -AcceptEula
```

Linux:

```bash
ACCEPT_EULA=1 ./install.sh 21.1.77 https://auth.example.com
```

Скрипт:
1. скачивает установщик NeoForge и ставит сервер в `server/`;
2. скачивает `authlib-injector.jar` (с Lumora Auth, если доступен, иначе с официального зеркала);
3. пишет в `server/user_jvm_args.txt` память и `-javaagent:authlib-injector.jar=<AuthUrl>/api/yggdrasil`;
4. копирует `config/server.properties` (если его ещё нет);
5. пишет `eula=true`, только если передан `-AcceptEula` / `ACCEPT_EULA=1` — передавайте его, если прочитали и
   принимаете [EULA Minecraft](https://aka.ms/MinecraftEULA). Без флага сервер не запустится, пока вы сами
   не поставите `eula=true` в `server/eula.txt`.

Запуск: `server/run.bat` или `server/run.sh` (их создаёт NeoForge, они читают `user_jvm_args.txt`).

Версию NeoForge берите ту же, что указана у сборки в админке Lumora Auth.
Серверные моды — из той же сборки (файлы с пометкой `server`/`both`), кладутся в `server/mods/`.

## На сервере (Linux)

1. Java 21 (`sudo apt install openjdk-21-jre-headless`), пользователь `minecraft`, код в `/opt/lumora-gameserver`.
2. `ACCEPT_EULA=1 ./install.sh <версия NeoForge> https://auth.example.com` — адрес сайта Lumora с HTTPS.
3. Моды и конфиги сервера — из той же сборки в админке (файлы «Везде» и «Только сервер») в `server/mods`, `server/config`.
4. Автозапуск: `deploy/lumora-gameserver.service` (инструкция внутри файла). Откройте порт 25565.

В админке у сервера укажите его домен или IP — лаунчер добавит его в список серверов игры.

## Изолированный test-agent

До отдельного одобренного релиза Linux x64 кандидата можно установить как дополнительную службу
`lumora-agent-test` через `deploy/install-test-agent.sh`. Она использует отдельного системного пользователя,
конфигурацию и каталог данных, проверяет SHA-256, HTTPS и cgroup v2, и отказывается перезаписывать прежнюю
тестовую установку. Stable-служба `lumora-agent` и игровые серверы, назначенные ей, не меняются.

Скопируйте скрипт и бинарник на тестовый Linux-хост. В **Агенты → Добавить агента** создайте одноразовый токен.
Скрипт попросит вставить его скрытым вводом, чтобы секрет не попал в историю команд. Передайте ему SHA-256 из файла
`SHA256SUMS` и HTTPS-адрес панели:

```bash
sudo bash ./install-test-agent.sh \
  --binary ./lumora-agent \
  --sha256 'REPLACE_WITH_SHA256_FROM_SHA256SUMS' \
  --url https://mc.4ntares.ru \
  --name isolated-test-linux
```

Назначайте новой службе только серверы, помеченные как тестовые. Проверка: `systemctl status lumora-agent-test`
и `journalctl -u lumora-agent-test -n 100 --no-pager`. Кандидат не имеет release-updater и не является заменой
стабильного агента.
