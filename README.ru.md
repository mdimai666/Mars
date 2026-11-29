<p align="center">
  <a href="https://Mars-dotnet.org/#gh-light-mode-only">
    <img src="assets/mars-logo.svg" width="318px" alt="Mars logo" />
  </a>
</p>

<h3 align="center">Создавайте сайты, API и автоматизации на .NET — визуально, а когда нужно — кодом.</h3>

<p align="center">Mars — открытая платформа визуального программирования: flow-движок в духе Node-RED, полноценная CMS и C#-бэкенд в одном продукте. Self-hosted или облако — всё под вашим контролем.</p>

<p align="center"><a href="https://cloud.mdimai666.ru/my/register?source=github1">Попробовать в облаке</a> · <a href="https://Mars-dotnet.org/demo">Живое демо</a> · <a href="#быстрый-старт">Развернуть у себя</a></p>

<p align="center">
  <span>Русский</span> · <a href="README.md">English</a>
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/mdimai666.Mars.Core">
    <img src="https://img.shields.io/nuget/v/mdimai666.Mars.Core" alt="NuGet Version" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/license-MIT-green.svg" alt="License" />
  </a>
  <a href="https://dotnet.microsoft.com/download">
    <img src="https://img.shields.io/badge/.NET-10.0-blue.svg" alt=".NET Version" />
  </a>
</p>

<br>

<p align="center">
  <a href="https://Mars-dotnet.org">
    <img src="assets/Mars_gif.gif" alt="Mars Platform" />
  </a>
</p>

<br>

## Зачем Mars?

Большинство инструментов заставляют выбирать: либо no-code-конструктор, у которого есть потолок, либо фреймворк, где в сотый раз пишешь CRUD, авторизацию и админку. Mars снимает этот выбор.

Вы начинаете с **соединения нод на холсте** — HTTP-эндпоинты, SQL-запросы, шаблоны, циклы, почта, MQTT — и получаете рабочий сайт, API или автоматизацию без кода. Как только блока не хватает, **внутри того же флоу вы пишете на C#** — с автодополнением и всей экосистемой .NET. Всё это — одна модель данных, одна админ-панель, одно развёртывание.

**Коротко: визуальный движок Node-RED, контентная модель WordPress и настоящая C#-платформа — под одной крышей, по лицензии MIT.**

## Что можно построить

| Задача | Что даёт Mars |
|--------|---------------|
| **Контентный сайт или магазин** | Произвольные типы записей с 14 типами полей, связями, медиа, таксономиями, мультиязычностью — всё в современной админ-панели |
| **REST API с логикой** | Эндпоинты определяются визуально: запросы к базам, трансформация и валидация данных, JSON-ответы — без бойлерплейта контроллеров |
| **Бизнес-автоматизация** | Флоу по расписанию (cron, интервалы), событийные пайплайны, обработка файлов, email-уведомления, запуск внешних инструментов |
| **IoT и устройство-ориентированные сценарии** | MQTT-ноды приём/отправка, слушатели событий, HTTP-приём данных — устройства подключаются к дашбордам и алертам |
| **Пайплайны данных / ETL** | Перемещение и трансформация данных между PostgreSQL, MsSQL, MySQL, REST API и файлами; экспорт в Excel |
| **Внутренние инструменты** | Админ-страницы, дашборды, согласования — из тех же блоков, отдаются как Blazor UI |

## Как это устроено

### Визуальные флоу, настоящий код
- **55+ типов нод из коробки**: HTTP in/out, SQL, C#, шаблоны (Handlebars/Scriban), циклы, условия, очереди, почта, MQTT, файлы, переменные, отладка — и новые через плагины
- **Flow-редактор** — перетаскивайте, соединяйте, запускайте и **отлажив прямо на холсте**: пошаговое выполнение, инспекция данных на связях
- **C#-ноды** с внутритекстовым редактированием и автодополнением (Roslyn), когда визуальных блоков не хватает; переиспользуемые функции и микросхемы собираются в более крупные флоу

### Движок контента, а не демо-CMS
- Любая сущность — статьи, товары, заказы, лиды — это **PostType** с типизированными полями: текст, числа, даты, селекты, **связи**, файлы, изображения и **вычисляемые Query-поля**, резолвящиеся при чтении
- Категории, таксономии, мультиязычный контент, медиатека с обработкой изображений

### Единый слой данных
- **PostgreSQL, MsSQL, MySQL** как основные хранилища; **REST-эндпоинты и файлы** — полноправные источники данных
- Визуальная интроспекция схем, SQL-ноды к любой подключённой базе, резервные копии и исследование данных из админки

### AI внутри продукта
- Интеграция **Semantic Kernel** — LLM-инструменты как ноды внутри ваших флоу
- **AI-агент в чате админ-панели**, который сам создаёт страницы, контент и флоу
- AI-помощь в разборе схемы базы данных

### Расширяется без форка
- **.NET-плагины, загружаемые в runtime** — и бэкенд-сервисы, и фронтенды на Blazor WebAssembly: собираются из [шаблона](https://github.com/mdimai666/MyMarsPlugin), загружаются через админку, распространяются через маркетплейс
- Даже управление Docker поставляется так — официальным плагином **Mars.DockerPlugin**, а не раздуванием ядра

### Фронтент на ваш выбор
- Контент отдаётся как **Blazor SPA, серверный HTML, шаблоны или чистый JSON API**
- React/Vue/Angular или мобильные клиенты работают с теми же эндпоинтами
- Админ-панель — Blazor WebAssembly SPA на той же плагинной поверхности

### Готов к продакшену
- **Планировщик задач** (Quartz.NET) — cron, интервалы, тайминг на уровне нод
- **OpenTelemetry**: трейсинг и метрики, Prometheus-эндпоинт
- Роли и права, SSO/OAuth, структурированное логирование
- Один Docker-образ или `Mars.exe`; Windows, Linux, macOS

## Быстрый старт

### Docker

```bash
docker run -d --name mars-app \
  -w /app -p 5005:80 \
  -e "ConnectionStrings__DefaultConnection=Host=host.docker.internal:5432;Database=mars_app;Username=postgres;Password=your_password" \
  mdimai666/mars:latest
```

Затем откройте `http://localhost:5005`.

Файл compose и боевые настройки: [docker-compose.yml](https://mdimai666.github.io/Mars/files/docker/docker-compose.yml) · [appsettings.Production.json](https://mdimai666.github.io/Mars/files/docker/appsettings.Production.json)

### Из исходников

Требования: [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download) или [Visual Studio 2022](https://visualstudio.microsoft.com/ru/vs/community/)

```bash
git clone https://github.com/mdimai666/Mars.git
cd Mars
cp appsettings.json appsettings.Local.json
# Отредактируйте appsettings.Local.json — укажите подключение к базе
dotnet watch run --project src/Mars.WebApp
```

### Скачать

Загрузите последний релиз с [GitHub Releases](https://github.com/mdimai666/Mars/releases) и запустите `Mars.exe`.

## Документация

- [Документация разработчика](https://mdimai666.github.io/Mars/) — руководства и справочник API
- [Руководство по быстрому старту](https://mdimai666.github.io/Mars/md/QuickStart.md)
- [Разработка плагинов](https://github.com/mdimai666/MyMarsPlugin) — собирайте собственные ноды

## Стек технологий

**.NET 10** / ASP.NET Core · **Blazor** (Server + WebAssembly) · **EF Core** (PostgreSQL, MsSQL, MySQL) · **Quartz.NET** · **Semantic Kernel** · **OpenTelemetry** · **MQTTnet** · шаблоны Handlebars/Scriban

Разворачивайте где угодно: bare metal, Docker, Kubernetes, AWS/Azure/GCP/DigitalOcean.

## Сообщество и поддержка

- [GitHub](https://github.com/mdimai666/Mars) — баг-репорты и вклад в проект приветствуются
- [Сайт](https://Mars-dotnet.org) — обзор и новости
- [Документация](https://mdimai666.github.io/Mars/) — руководства и справочник API

## Лицензия

MIT License — см. [LICENSE](./LICENSE)
