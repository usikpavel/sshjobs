# sshjobs

**MCP-сервер, CLI и веб-дашборд для долгих SSH-команд.**

<!-- mcp-name: io.github.usikpavel/sshjobs -->

[![nuget](https://img.shields.io/nuget/v/SshJobs)](https://www.nuget.org/packages/SshJobs)
![OS](https://img.shields.io/badge/OS-Windows%20%7C%20Linux%20%7C%20macOS-blue)
[![license](https://img.shields.io/badge/license-MIT-green)](https://github.com/usikpavel/sshjobs/blob/v0.1.1/LICENSE)

[English](https://github.com/usikpavel/sshjobs/blob/v0.1.1/README.md) | **Русский**

`sshjobs` запускает долгие команды на удалённых машинах по SSH и держит их живыми после обрыва
соединения: сборки, деплои, бэкапы, чтение логов. Это .NET-инструмент с тремя лицами:

- **MCP-сервер** — агент запускает команду, читает лог, ищет по нему, ждёт строку, убивает команду;
- **CLI** — те же операции из терминала, включая разовый `exec`;
- **дашборд** — локальная страница со списком команд и живым хвостом лога.

[![Дашборд sshjobs](https://raw.githubusercontent.com/usikpavel/sshjobs/v0.1.1/assets/sshjobs-ui.png)](https://raw.githubusercontent.com/usikpavel/sshjobs/v0.1.1/assets/sshjobs-ui.png)

*Нажмите на картинку, чтобы открыть скриншот целиком. Показан дашборд с демо-командами.*

> **Статус: 0.1.1.** Имена команд и MCP-инструментов могут меняться до 1.0.

> **Используется в [Solo .NET Harness](https://github.com/usikpavel/solo-dotnet-harness): харнесс поднимает сервис задачей VS Code и даёт агенту MCP-сервер `sshjobs`.**

## Что такое sshjobs?

`sshjobs` превращает долгую SSH-команду в задачу с id, состоянием, кодом возврата и логом на целевой
машине.

SSH-сессия умирает вместе с терминалом. Двадцатиминутная сборка умирает вместе с ней, и следующая
попытка начинается с нуля. `nohup` оставляет процесс, но не результат: лог всё равно надо искать
руками, хост помнить, а код возврата копировать глазами.

Главная проблема — агент. Ассистент работает шагами и теряет терминал между ними. `ssh_exec`,
который блокируется на двадцать минут, бесполезен; интерактивную сессию следующий вызов не продолжит.

`sshjobs` отделяет команду от соединения:

- команда работает под `setsid` (Linux) или через WMI (Windows) и переживает SSH-сессию;
- у каждой команды есть id, состояние, код возврата и файл лога на целевой машине;
- запуск, чтение, ожидание и убийство — разные вызовы, поэтому агент или скрипт может вернуться
  в любой момент;
- одна и та же команда видна в CLI, в MCP и на дашборде.

## Ключевые возможности

- **Долгие команды перестают пугать.** Деплой или прогон тестов идёт как задача; ноутбук можно
  закрыть, хвост лога прочитать потом.
- **Агент не ждёт заблокированный вызов.** `ssh_start` возвращает id сразу, `ssh_wait` ждёт
  регулярку или таймаут, `ssh_tail` отдаёт новые байты от смещения.
- **Одно место для всех хостов.** `hosts.json` перечисляет Linux- и Windows-машины; платформа
  решает, как обёрнута команда, а имена MCP-инструментов не меняются.
- **Лог лежит на машине, а не в буфере терминала.** `ssh_grep` и `ssh_head` ищут по удалённому логу,
  поэтому многомегабайтный вывод не едет по сети целиком.
- **Задачи переживают чат с агентом.** Каталог состояния общий для всех пользователей из
  `hosts.json`, поэтому команду, запущенную одним аккаунтом, видит другой.

## Примеры

```bash
sshjobs                      # запуск сервиса: MCP-эндпоинт и дашборд
sshjobs exec --host build "systemctl status nginx"
# дальше из агента или MCP-клиента:
# ssh_start → ssh_status / ssh_tail → ssh_wait → ssh_kill
```

## Когда не подходит

Разовые команды на секунду (проще обычный `ssh`), парк из десятков машин с инвентарём и
оркестрацией (нужен инструмент управления конфигурацией), хосты, где нельзя получить
неинтерактивную оболочку и каталог состояния с записью.

## Требования

- .NET 10 SDK или среда ASP.NET Core на Windows, Linux или macOS. Дашборд использует общую среду
  ASP.NET Core; в SDK она есть.
- SSH-доступ к целевым хостам (Linux или Windows) по ключу. Вход по паролю не поддерживается;
  пароль sudo, если нужен, читается из файла.
- Каталог состояния с записью на каждом хосте: `/var/tmp/sshjobs` на Linux, `C:\ProgramData\sshjobs`
  на Windows.
- `setsid` на Linux (обычно есть) и PowerShell 5.1+ на Windows.
- `hosts.json` хотя бы с одним хостом; инструмент его не создаёт.

## Установка

Глобальный инструмент (обычный вариант для рабочей машины):

```bash
dotnet tool install -g SshJobs
sshjobs --version
```

Локальный инструмент внутри репозитория:

```bash
dotnet new tool-manifest
dotnet tool install SshJobs
dotnet tool run sshjobs --version
```

## Настройка

Создайте `~/.sshjobs/hosts.json` (или передайте `--config`, или задайте `SSHJOBS_CONFIG`):

```json
{
  "projectName": "home-lab",
  "defaultHost": "build",
  "remoteStateDir": "/var/tmp/sshjobs",
  "maxOutputBytes": 32768,
  "retentionHours": 24,
  "trustFile": "known_hosts",
  "hostKeyPolicy": "tofu",
  "hosts": {
    "build": {
      "host": "build.example.com",
      "port": 22,
      "user": "deploy",
      "keyFile": "keys/id_ed25519",
      "platform": "linux"
    },
    "winbox": {
      "host": "192.0.2.10",
      "user": "admin",
      "keyFile": "keys/id_rsa",
      "knownHostsFile": "known_hosts",
      "platform": "windows"
    }
  }
}
```

**Одно правило путей:** каждый относительный путь в `hosts.json` (`keyFile`, `trustFile`,
`knownHostsFile`, `passphraseFile`, `sudoPasswordFile`) считается от каталога `hosts.json`, а не от
текущего каталога. Абсолютные пути используются как есть.

Порядок поиска конфига: `--config <путь>`, `SSHJOBS_CONFIG`, `~/.sshjobs/hosts.json`.

| Поле | По умолчанию | Смысл |
|---|---|---|
| `projectName` | имя каталога | Заголовок на дашборде; пусто — имя каталога конфига |
| `defaultHost` | — | Хост, если вызов не назвал другой |
| `remoteStateDir` | `/var/tmp/sshjobs` | Каталог состояния на Linux-хостах (режим `2770`, общий для пользователей хоста) |
| `maxOutputBytes` | `32768` | Сколько байт MCP-инструмент отдаёт за один вызов |
| `retentionHours` | `24` | Завершённые команды старше этого срока удаляются (`0` — никогда) |
| `cleanupIntervalMinutes` | `2` | Как часто идёт фоновая очистка |
| `logMaxBytes` | `8388608` | Лог выше этого размера обрезается до начала и конца (`0` — без предела) |
| `logCollapseCr` | `true` | Схлопывать перерисовки `\r` при записи лога, как в терминале |
| `trustFile` | `known_hosts` | Файл, в который инструмент имеет право дописывать ключи хостов |
| `hostKeyPolicy` | `tofu` | `knownHosts` (отказ неизвестным), `tofu` (запомнить), `insecure` |
| `hosts` | — | Карта `имя → хост` |

Запись хоста: `host`, `port` (22), `user`, `keyFile` (приватный ключ), `askpassCommand` (печатает
парольную фразу ключа в stdout; это команда Windows — на Linux и macOS используйте
`passphraseFile`), `passphraseFile`, `knownHostsFile`, `sudoPasswordFile`, `platform` (`linux` или
`windows`), `stateDir` (переопределяет `remoteStateDir` для этого хоста).

## Запуск

```bash
sshjobs
```

Процесс и есть сервис: MCP-эндпоинт `http://127.0.0.1:9179/mcp`, дашборд `http://127.0.0.1:9179/`.
Слушает только петлевой интерфейс. Опции: `--port` / `SSHJOBS_PORT`, `--config`, `--exit-with <pid>`
(завершиться вместе с родительским процессом), `--mcp-config <путь>` (файл self-nudge).

Запись в MCP-клиенте:

```json
{
  "mcpServers": {
    "sshjobs": { "url": "http://127.0.0.1:9179/mcp" }
  }
}
```

## MCP-инструменты

| Инструмент | Что делает |
|---|---|
| `ssh_exec` | Запустить команду и дождаться её (с таймаутом); вернуть вывод и код |
| `ssh_start` | Запустить команду, сразу вернуть id |
| `ssh_status` | Состояние, код возврата, pid, размер лога |
| `ssh_tail` | Новые байты лога от смещения |
| `ssh_head` | Первые строки лога |
| `ssh_grep` | Поиск по удалённому логу регуляркой |
| `ssh_wait` | Ждать завершения команды или появления регулярки |
| `ssh_kill` | Убить работающую команду |
| `ssh_cleanup` | Удалить завершённые команды старше N часов |
| `ssh_jobs` | Список команд с короткими статусами |
| `ssh_hosts` | Список хостов из `hosts.json` и хост по умолчанию |

Backend команд выбирается по платформе хоста. На Linux команда идёт через `bash -lc` под `setsid`;
на Windows — через PowerShell, запущенный через WMI, чтобы процесс не был ребёнком `sshd`. Перед
созданием команды на Windows текст проверяется парсером PowerShell: при синтаксической ошибке
`ssh_start` и `ssh_exec` сразу возвращают номер строки и столбца, а job не появляется. Файлы
команд лежат в `/var/tmp/sshjobs` или `C:\ProgramData\sshjobs`; формат один, поэтому имя инструмента
и форма ответа не зависят от платформы.

## Дашборд

Дашборд показывает команды из каталога состояния: состояние, код возврата, размер, время старта,
живой хвост лога. Тексты по умолчанию английские; кнопка переключает на русский и запоминает выбор
в `localStorage`. Строки можно помечать и удалять; очистка идёт по `retentionHours`.

## CLI

```bash
sshjobs exec --host build "systemctl status nginx"
sshjobs selftest        # соединение, базовые команды
sshjobs selftest-jobs   # start → status → tail → grep → wait → kill
sshjobs selftest-logcap # обрезка лога
sshjobs selftest-cr     # схлопывание перерисовок
```

`exec` — для скриптов и аварийных случаев; основной путь для агентов — MCP-инструменты.

## Безопасность

- Сервер слушает `127.0.0.1`; аутентификации нет и она не нужна для петлевого сервиса. Не выставляйте
  порт в сеть.
- Ключи, `known_hosts`, `hosts.json` и логи остаются на вашей машине и на целевых хостах. В этом
  репозитории нет хостов, ключей и паролей.
- Ключи хостов проверяются по `trustFile` и `knownHostsFile`. `tofu` запоминает первый увиденный
  ключ; когда список стабилен, переключитесь на `knownHosts`.
- Пароль sudo читается из файла, указанного в `hosts.json`, и передаётся в `sudo -S`, а не хранится
  в аргументах процесса.

## Сборка и тесты

```bash
dotnet build sshjobs.slnx
dotnet run --project tests/SshJobs.Tests/SshJobs.Tests.csproj
dotnet pack src/SshJobs/SshJobs.csproj -c Release -o nupkg
```

Тестовый проект — TUnit (`Microsoft Testing Platform`). В пакете лежат `tools/net10.0/any/sshjobs.dll`,
`wwwroot/**` (дашборд и словари) и `.mcp/server.json`.

## Обновление и удаление

```bash
dotnet tool update -g SshJobs
dotnet tool uninstall -g SshJobs
```

После обновления работающий сервис нужно перезапустить: процесс держит старую версию.

## Лицензия

MIT. См. [LICENSE](https://github.com/usikpavel/sshjobs/blob/v0.1.1/LICENSE).
