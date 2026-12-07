# serena-mcp-proxy

[English](README.md) | **Русский**

MCP-прокси и менеджер инстансов для [Serena.DotNet](https://github.com/d-german/serena-dotnet): один инстанс Serena на проект или worktree, транспорты stdio и streamable HTTP, команды для просмотра, остановки и перезапуска инстансов.

> **Статус: 0.1.0-preview.1.** MVP только для Windows. CLI и набор инструментов могут меняться до 1.0.

Сама Serena — [oraios/serena](https://github.com/oraios/serena) от Oraios AI. Проект не связан с Oraios AI. Встроенный бэкенд — [Serena.DotNet](https://github.com/d-german/serena-dotnet) 0.7.2 (MIT), самостоятельная .NET-реализация, вдохновлённая oraios/serena; это не форк Python-проекта.

## Зачем прокси

Каждый MCP-клиент запускает свой серверный процесс. Без прокси это значит, что каждый клиент поднимает свою Serena — тяжёлый процесс с Roslyn и языковыми серверами. Несколько клиентов на одном проекте — несколько копий, каждая ест память и долго стартует.

Прокси делает просто: держит одну Serena на проект (или worktree), а аргумент `root` в каждом вызове решает, в какую из них отправить запрос.

- несколько клиентов и агентов делят одну Serena на каталог;
- первый запуск происходит один раз, дальше вызовы идут в уже прогретый инстанс;
- прокси сам запускает инстансы и гасит их вместе с собой (job object Windows);
- `serena_health` отвечает, готов ли инстанс для каталога или ещё поднимается.

## Почему .NET-бэкенд

Прокси не управляет Python-версией Serena: он встраивает [Serena.DotNet](https://github.com/d-german/serena-dotnet) — .NET-реализацию той же поверхности инструментов. Это часть продукта, а не деталь реализации:

- **Один рантайм.** Прокси и бэкенд — C#/.NET; ни в установке, ни в дереве процессов нет Python, `uv` и `uvx`.
- **Меньше процессов и памяти.** Один инстанс бэкенда делится всеми клиентами и всеми вызовами для корня, вместо Python-сервера (и его дочерних языковых серверов) на каждого клиента.
- **Быстрее старт и вызовы.** Путь на C# не платит за интерпретатор Python и пакетное окружение, а вызовы остаются внутри одного пула процессов; Roslyn и .NET Runtime — родной стек для C#.
- **Один язык для управления.** Жизненный цикл инстансов (скан процессов WMI, job objects Windows, `taskkill`), HTTP-транспорт, логи и инструменты написаны на том же языке, что и бэкенд, поэтому прокси управляет им напрямую и растёт без второй экосистемы.
- **Один протокол, без запасных путей.** Прокси говорит MCP с клиентами и MCP поверх streamable HTTP с бэкендом; альтернативных бэкендов и деградированных режимов нет.

Оригинальная Serena ([oraios/serena](https://github.com/oraios/serena), Python) остаётся эталонной реализацией; берите её для широты и зрелости. Этот проект — для .NET-first сценария.

## Требования

- Windows 10 или 11 (MVP использует WMI, job objects и `taskkill`).
- .NET 10 SDK для `dnx` или .NET 10 Runtime для установки через `dotnet tool`.

*Бэкенд встроен: отдельная установка Serena, Python, `uv` и `uvx` не нужны.*

## Установка

Три способа запустить один и тот же инструмент; бинарник и встроенный бэкенд одинаковы, различаются только версионирование и запуск.

| Режим | Команда | Где пиннится версия | Когда удобен |
|---|---|---|---|
| `dnx` (разово) | `dnx SerenaMcpProxy@0.1.0-preview.1 --yes` | в команде / конфиге MCP | клиенты MCP, умеющие `dnx`; без установки |
| Глобальный тул | `dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1` | на машине | одна версия для всех проектов; `serena-mcp-proxy` в PATH |
| Локальный тул | `dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1` с манифестом | в репозитории | версия пиннится в git и воспроизводится `dotnet tool restore`; запуск `dotnet tool run serena-mcp-proxy` |

Все три разрешают один и тот же NuGet-пакет (с `tools/net10.0/any/backend/`) и запускают одну и ту же команду. Инструмент не «только глобальный»: ничего не требует глобальной установки или состояния на машине.

Разовый запуск через `dnx` (без глобальной установки):

```bash
dnx SerenaMcpProxy@0.1.0-preview.1 --yes
```

Глобальный инструмент:

```bash
dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1
serena-mcp-proxy --help
```

Локальный инструмент с манифестом:

```bash
dotnet new tool-manifest # если в репозитории ещё нет .config/dotnet-tools.json
dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1
dotnet tool restore
```

С локальным тулом MCP-клиент запускает `dotnet tool run serena-mcp-proxy`, а рабочим каталогом ставит репозиторий (или использует абсолютный путь к shim локального тула).

## Настройка MCP-клиента

### stdio: свой процесс прокси на клиента

```json
{
  "mcpServers": {
    "serena": {
      "command": "dnx",
      "args": ["SerenaMcpProxy@0.1.0-preview.1", "--yes"],
      "env": { "SERENA_PROXY_DEFAULT_ROOT": "D:\\work\\my-repo" }
    }
  }
}
```

Прокси спрашивает корни у клиента (`roots/list`); `SERENA_PROXY_DEFAULT_ROOT` — запасной корень.

### Streamable HTTP: один прокси, много агентов

Запустите прокси один раз (например, задачей VS Code) и направьте на него всех клиентов:

```bash
serena-mcp-proxy --transport http --port 9181 --root "D:\work\my-repo"
```

```json
{
  "mcpServers": {
    "serena": { "type": "streamableHttp", "url": "http://localhost:9181/mcp" }
  }
}
```

Диагностика без вызова Serena: `http://localhost:9181/health`.

## Аргумент root

В HTTP-режиме корень по умолчанию — только запасной. **В каждом `tools/call` обязателен `root`** — корень проекта или worktree, не путь к файлу. Прокси поднимает или находит инстанс для этого корня, поэтому один прокси обслуживает несколько worktree:

```json
{ "name": "find_symbol", "arguments": { "root": "D:\\work\\my-repo", "name_path_pattern": "MyClass" } }
```

Без `root` прокси отказывает и объясняет, что передать. Первый вызов в новом корне может ответить «инстанс ещё поднимается — повторите вызов»; повторите через несколько секунд или сначала вызовите `serena_health`.

`--solution` необязателен. Без него бэкенд сам находит solution в корне; передавайте его, когда в корне несколько решений или нужен фиксированный C#-scope.

## Команды

| Команда | Что делает |
|---|---|
| `serena-mcp-proxy status [--json]` | Живые инстансы: порт, pid, память, держит ли процесс порт, корень. `--json` — стабильный машинный контракт. |
| `serena-mcp-proxy ensure <root>` | Поднять инстанс для корня (прогрев), печатает порт. |
| `serena-mcp-proxy stop <root>` | Погасить инстанс корня. |
| `serena-mcp-proxy stop --all` | Погасить все живые инстансы на машине. |
| `serena-mcp-proxy restart <root>` | Погасить и поднять заново — перечитывает модель проектов после сборки. |
| `serena-mcp-proxy prune [--dry-run] [--config <file>]` | Убрать из `~/.serena/serena_config.yml` пути, которых нет на диске, и погасить их инстансы. |
| `serena-mcp-proxy nudge [--port 9181] [--config <file>]` | Переключить `url` в `.comate/mcp.json`, чтобы клиент Comate переподключился. |

## Опции

| Опция | По умолчанию | Значение |
|---|---|---|
| `--transport` | `stdio` | `stdio` или `http`. |
| `--port` | `9181` | Порт HTTP-транспорта. |
| `--first-port` | `9182` | Первый порт пула инстансов. |
| `--root` | текущий каталог | Корень по умолчанию (запасной — `SERENA_PROXY_DEFAULT_ROOT`). |
| `--backend-exe` | `backend/serena.exe` рядом с прокси | Для разработки: локальная сборка Serena вместо встроенной. |
| `--solution` | нет | Scope C#-решения, передаётся как `SERENA_CSHARP_SOLUTIONS`; относительный путь считается от корня каждого инстанса, несколько путей — через `;`. |
| `--self-nudge` | `on` | В HTTP-режиме переключать `url` в конфиге Comate, если клиент не пришёл после старта. |

Окружение: `SERENA_PROXY_LOG` переопределяет путь лога прокси; `SERENA_PROXY_DEFAULT_ROOT` задаёт корень по умолчанию.

Логи: `%LOCALAPPDATA%\serena-mcp-proxy\logs` (логи инстансов — в `instances`).

## Как устроено

- **Пул.** Ключ — нормализованный путь корня, значение — клиент к живому инстансу. Вызовы одного корня делят инстанс, разные деревья не мешают друг другу.
- **Транспорты.** stdio: каждый клиент запускает свой прокси, корень сессии приходит из `roots/list`. HTTP: один процесс обслуживает всех; заголовок `Mcp-Session-Id` только разделяет id запросов, а каждый вызов маршрутизируется своим `root`.
- **Жизненный цикл.** В HTTP-режиме прокси вступает в анонимный job object Windows, поэтому его инстансы (и их дочерние процессы) умирают вместе с прокси даже при жёстком убийстве. `stop` и `restart` работают и из CLI.
- **Список инструментов.** Снимок `tools/list` Serena берётся один раз и отдаётся из памяти; прокси добавляет `root` в каждую схему и свой инструмент `serena_health`.
- **Отмена.** `notifications/cancelled` отменяет соответствующий запрос `HttpClient` к Serena.
- **Ошибки протокола.** Отсутствующий или неверный `root`, аргументы не объектом и опечатки в имени инструмента получают понятное сообщение прокси; путь из другого дерева — оговорку в ответе.

## Сборка из исходников

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

`dotnet pack` публикует `Serena.Cli` и вкладывает его в `tools/net10.0/any/backend/`. Имя `Serena.slnx` унаследовано от upstream-решения Serena.DotNet; оно собирает бэкенд и прокси вместе.

## Границы

- Только Windows; Linux и macOS пока не поддерживаются.
- Один бэкенд: встроенный Serena.DotNet. `--backend-exe` — для разработки, а не второй поддерживаемый бэкенд.
- Прокси управляет процессами локальной машины; это не хостинговый и не многопользовательский сервис.
- `0.x` preview: вывод команд и схемы инструментов могут меняться.

## Родственные проекты

- [oraios/serena](https://github.com/oraios/serena) — оригинальная Serena (Python; приложение — GPL-3.0-or-later, SolidLSP — MIT).
- [d-german/serena-dotnet](https://github.com/d-german/serena-dotnet) — .NET-бэкенд Serena, который встроен в пакет (MIT).
- [SerenaPool](https://github.com/QyQj/serena-pool) — родственный проект: один инстанс Serena на проект для MCP-клиентов.

## Лицензия

MIT. Встроенный бэкенд — MIT (Damon German), копирайт сохраняется; см. [LICENSE](LICENSE) и [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Происхождение upstream и правила ребейза: [UPSTREAM.md](UPSTREAM.md).
