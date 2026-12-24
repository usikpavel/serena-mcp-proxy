![serena-mcp-proxy](assets/serena-banner.png)

![Serena MCP Proxy в работе с issue-worktree: задачи, worktree, ветки git и один прокси на каждое дерево задачи](assets/layout.svg)

# serena-mcp-proxy

[![nuget](https://img.shields.io/nuget/vpre/SerenaMcpProxy)](https://www.nuget.org/packages/SerenaMcpProxy)
![OS](https://img.shields.io/badge/OS-Windows%20%7C%20Linux-blue)
[![license](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![backend](https://img.shields.io/badge/Serena.DotNet-0.7.2-orange)](https://github.com/d-german/serena-dotnet)

[English](README.md) | **Русский**

Небольшой прокси для [Serena.DotNet](https://github.com/d-german/serena-dotnet). Он держит одну Serena на проект (или worktree), даёт многим MCP-клиентам работать с ней вместе и умеет показывать, останавливать и перезапускать эти процессы.

> **Статус: 0.1.6.** Windows 10/11 и Linux x64. В версиях 0.x команды и имена инструментов ещё могут меняться до 1.0.

Serena — оригинальный проект Oraios AI: [oraios/serena](https://github.com/oraios/serena). Наш проект не входит в него. В пакет входит [Serena.DotNet](https://github.com/d-german/serena-dotnet) 0.7.2 (MIT) — отдельная .NET-версия Serena, не форк Python-кода. Инструмент используется в [Solo .NET Harness](https://github.com/usikpavel/solo-dotnet-harness) — рабочем месте AI-агента для соло .NET-разработчика.

## Что такое serena-mcp-proxy?

`serena-mcp-proxy` стоит между MCP-клиентами и Serena.DotNet: клиенты шлют вызовы в один прокси, а прокси по `root` направляет каждый вызов в общий процесс Serena для этого каталога.

Каждый MCP-клиент запускает свой серверный процесс. Без прокси каждый клиент поднимает свою Serena — тяжёлый процесс со службой компилятора C# (Roslyn) и языковыми серверами. Несколько клиентов на одном проекте — несколько копий: больше памяти, медленнее старт.

Аргумент `root` в каждом вызове говорит, к какому каталогу отправить запрос.

- много клиентов и агентов делят одну Serena на каталог;
- первый запуск происходит один раз, дальше вызовы идут в уже прогретый процесс;
- прокси сам запускает процессы и гасит их вместе с собой (`KillOnParentExit`: job object на Windows, `PR_SET_PDEATHSIG` на Linux);
- `serena_health` отвечает, готов ли процесс для каталога или ещё поднимается.

Похожую задачу решает [SerenaPool](https://github.com/QyQj/serena-pool): он делит между клиентами Python-воркеры Serena с REPL. Наш прокси устроен иначе: отдаёт клиентам собственные инструменты Serena на .NET-бэкенде и может обслуживать многих агентов через один HTTP-прокси.

## Почему .NET-бэкенд

Прокси не управляет Python-версией Serena. Он включает [Serena.DotNet](https://github.com/d-german/serena-dotnet) — .NET-версию тех же инструментов для AI-агентов. Это часть продукта, а не скрытая деталь:

- **Один рантайм.** Прокси и бэкенд — C#/.NET. Не нужно ставить Python, `uv` или `uvx` и не нужно запускать Python-процесс.
- **Меньше процессов и памяти.** Один процесс бэкенда обслуживает всех клиентов каталога; в Python-варианте сервер и его языковые серверы поднимаются на каждого клиента.
- **Быстрее старт и вызовы.** Не нужно поднимать интерпретатор Python и его пакеты; Roslyn и .NET — родной стек для C#.
- **Один язык для управления.** Управление процессами, HTTP, логи и инструменты написаны на том же языке, что и бэкенд.

Оригинальная Serena ([oraios/serena](https://github.com/oraios/serena), Python) остаётся самой зрелой версией. Берите её, когда нужна широта. Этот проект — для .NET-first сценария.

## Требования и ограничения

- Windows 10/11 или Linux x64. Управление процессами — средствами .NET 11; реестр инстансов заменяет WMI.
- .NET 11 SDK: в нём есть и `dnx`, и команды `dotnet tool`.
- macOS не поддерживается: у `KillOnParentExit` в .NET 11 нет реализации для macOS, поэтому гарантировать смерть инстансов вместе с прокси нельзя.
- Бэкенд лежит внутри пакета: Serena.DotNet. Отдельно Serena ставить не нужно; `--backend-exe` — для разработки, а не второй поддерживаемый бэкенд.
- Только локальная машина: прокси управляет локальными процессами и не является хостинговым или многопользовательским сервисом.

## Установка

Все три режима запускают один и тот же NuGet-пакет с одним и тем же бэкендом внутри; различаются только версионирование и запуск.

### dnx (разово)

```bash
dnx SerenaMcpProxy@0.1.2 --yes
```

Установка не нужна. Версия фиксируется в команде или в конфиге MCP-клиента.

### Глобальный тул

```bash
dotnet tool install -g SerenaMcpProxy --version 0.1.2
```

Одна версия для всех проектов на машине; команда `serena-mcp-proxy` появляется в PATH.

### Локальный тул

```bash
dotnet new tool-manifest # один раз на репозиторий
dotnet tool install SerenaMcpProxy --version 0.1.2
dotnet tool restore # после клона
```

Версия фиксируется в репозитории и восстанавливается `dotnet tool restore`. MCP-клиент запускает `dotnet tool run serena-mcp-proxy` из каталога репозитория.

## Настройка MCP-клиента

### stdio: свой процесс прокси на клиента

```json
{
  "mcpServers": {
    "serena": {
      "command": "dnx",
      "args": ["SerenaMcpProxy@0.1.2", "--yes"],
      "env": { "SERENA_PROXY_DEFAULT_ROOT": "D:\\work\\my-repo" }
    }
  }
}
```

Прокси спрашивает у клиента, какие каталоги открыты (`roots/list`). Если ответа нет, берёт `SERENA_PROXY_DEFAULT_ROOT`.

В примере используется `dnx`. С глобальным тулом укажите `command: "serena-mcp-proxy"`. С локальным — `command: "dotnet"` и `args: ["tool", "run", "serena-mcp-proxy"]`.

### Streamable HTTP: один прокси, много агентов

Запустите прокси один раз (например, задачей VS Code). Потом направьте на него всех клиентов:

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

В HTTP-режиме корень по умолчанию — только запасной. **В каждом `tools/call` обязателен `root`** — каталог проекта или worktree, не файл. Прокси запускает или находит процесс для этого каталога, поэтому один прокси обслуживает несколько worktree:

```json
{ "name": "find_symbol", "arguments": { "root": "D:\\work\\my-repo", "name_path_pattern": "MyClass" } }
```

В схеме каждого инструмента `root` отмечен обязательным. Без `root` прокси отказывает, перечисляет пришедшие аргументы и говорит, что передать. Первый вызов в новом каталоге может ответить «инстанс ещё поднимается — повторите вызов». Подождите несколько секунд и повторите или сначала вызовите `serena_health`.

## Команды

| Команда | Что делает |
|---|---|
| `serena-mcp-proxy status [--json]` | Работающие процессы: порт, pid, память, держит ли процесс порт, каталог. `--json` — стабильный машинный формат. |
| `serena-mcp-proxy ensure <root>` | Запустить процесс для каталога (прогрев), печатает порт. |
| `serena-mcp-proxy stop <root>` | Остановить процесс для каталога. |
| `serena-mcp-proxy stop --all` | Остановить все работающие процессы на машине. |
| `serena-mcp-proxy restart <root>` | Остановить и запустить заново — процесс перечитывает модель проектов после сборки. |
| `serena-mcp-proxy prune [--dry-run] [--config <file>]` | Убрать из `~/.serena/serena_config.yml` каталоги, которых нет на диске, и остановить их процессы. |
| `serena-mcp-proxy nudge [--port 9181] [--config <file>]` | Изменить `url` в `.comate/mcp.json` и вернуть обратно, чтобы клиент Comate переподключился. |

## Опции

| Опция | По умолчанию | Значение |
|---|---|---|
| `--transport` | `stdio` | `stdio` или `http`. |
| `--port` | `9181` | Порт для HTTP. |
| `--first-port` | `9182` | Первый порт пула процессов. |
| `--root` | текущий каталог | Каталог по умолчанию (запасной — `SERENA_PROXY_DEFAULT_ROOT`). |
| `--backend-exe` | `backend/serena.exe` рядом с прокси | Для разработки: локальная сборка Serena вместо встроенной. |
| `--solution` | нет | Scope C#-решения, передаётся как `SERENA_CSHARP_SOLUTIONS`. Передавайте, когда в каталоге несколько решений или нужен фиксированный scope. Относительный путь считается от каждого каталога; несколько путей — через `;`. |
| `--self-nudge` | `on` | В HTTP-режиме менять `url` в конфиге Comate, если клиент не пришёл после старта. |

Окружение: `SERENA_PROXY_LOG` меняет путь лога прокси; `SERENA_PROXY_DEFAULT_ROOT` задаёт каталог по умолчанию.

Логи: `%LOCALAPPDATA%\serena-mcp-proxy\logs` (логи процессов — в `instances`).

## Как устроено

- **Пул.** Ключ — полный путь каталога, значение — клиент к работающему процессу. Вызовы одного каталога делят процесс; разные каталоги не мешают друг другу.
- **Транспорты.** stdio: каждый клиент запускает свой прокси, каталог сессии приходит из `roots/list`. HTTP: один процесс обслуживает всех; каждый вызов маршрутизируется своим `root`.
- **Жизненный цикл.** Инстансы, запущенные сервером, используют `KillOnParentExit`: job object на Windows, `PR_SET_PDEATHSIG` на Linux. Language servers получают тот же флаг. Они умирают вместе с прокси даже при жёстком убийстве. `stop` и `restart` работают и из командной строки.
- **Инструменты.** Список инструментов Serena читается один раз и хранится в памяти. Прокси добавляет `root` в каждую схему и свой инструмент `serena_health`.
- **Отмена и ошибки.** `notifications/cancelled` отменяет соответствующий запрос к Serena. Отсутствующий или неверный `root`, аргументы не объектом и опечатки в имени инструмента получают понятное сообщение прокси. Путь из другого каталога — оговорку в ответе.

## Сборка из исходников

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

`dotnet pack` собирает `Serena.Cli` и кладёт его в `tools/net11.0/any/backend/`. Медленные тесты, проверка пакета и детали платформы: [BUILD.md](BUILD.md).

## Лицензия

MIT. Бэкенд внутри пакета — MIT (Damon German), копирайт сохраняется. См. [LICENSE](LICENSE) и [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). История upstream и правила ребейза: [UPSTREAM.md](UPSTREAM.md).
