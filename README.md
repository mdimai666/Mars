<p align="center">
  <a href="https://Mars-dotnet.org/#gh-light-mode-only">
    <img src="assets/mars-logo.svg" width="318px" alt="Mars logo" />
  </a>
</p>

<h3 align="center">Build websites, APIs, and automations on .NET — visually, then in code when you need it.</h3>

<p align="center">Mars is an open-source visual programming platform: a Node-RED-style flow engine, a full CMS, and a C# backend in one product. Self-hosted or cloud — you stay in control.</p>

<p align="center"><a href="https://cloud.mdimai666.ru/my/register?source=github1">Try the Cloud</a> · <a href="https://Mars-dotnet.org/demo">Live Demo</a> · <a href="#quick-start">Self-host</a></p>

<p align="center"><a href="README.ru.md">Русский</a> · <span>English</span></p>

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

## Why Mars?

Most tools make you choose: a no-code builder that hits a wall, or a framework where you rebuild CRUD, auth, and admin for the hundredth time. Mars removes the choice.

You start by **connecting nodes on a canvas** — HTTP endpoints, SQL queries, templates, loops, email, MQTT — and get a working site, API, or automation without writing code. The moment a block isn't enough, **you drop into C# right inside the flow** — with code completion and the full .NET ecosystem behind it. Everything shares one data model, one admin panel, one deployment.

**In short: Node-RED's visual engine, WordPress's content model, and a real C# application platform — under one roof, MIT-licensed.**

## What you can build

| Goal | What Mars gives you |
|------|---------------------|
| **Content site or storefront** | Custom content types with 14 field types, relations, media, taxonomies, multilingual content — managed in a modern admin panel |
| **REST API with logic** | Define endpoints visually, query databases, transform and validate data, return JSON — no controller boilerplate |
| **Business automation** | Scheduled flows (cron, intervals), event-driven pipelines, file processing, email notifications, external tool execution |
| **IoT and device workflows** | MQTT in/out nodes, event listeners, HTTP ingest — wire devices to dashboards and alerts |
| **Data pipelines / ETL** | Move and transform data between PostgreSQL, MsSQL, MySQL, REST APIs, and files; export to Excel |
| **Internal tools** | Admin pages, dashboards, and approval flows built from the same blocks — shipped as Blazor UI |

## How it works

### Visual flows, real code
- **55+ built-in node types**: HTTP in/out, SQL, C#, templates (Handlebars/Scriban), loops, switches, queues, email, MQTT, files, variables, debugging — and more via plugins
- **Flow-based editor** — drag, connect, run, and **debug live on the canvas**: step through execution, inspect payloads
- **C# code nodes** with inline editing and code completion (Roslyn scripting) when visual blocks reach their limit; reusable functions and micro-schemes compose into larger flows

### A content engine, not a demo CMS
- Any entity — articles, products, orders, leads — is a **PostType** with typed fields: text, numbers, dates, selects, **relations**, files, images, and **computed Query fields** resolved at read time
- Categories, taxonomies, multilingual content, media library with image processing

### One data layer for everything
- **PostgreSQL, MsSQL, MySQL** as primary stores; **REST endpoints and files** as first-class datasources
- Visual schema introspection, SQL nodes against any connected database, backups and data exploration from the admin

### AI inside the product
- **Semantic Kernel** integration — LLM tools available as nodes inside your flows
- An **AI chat agent in the admin panel** that creates pages, content, and flows for you
- AI-assisted database schema understanding

### Extend without forking
- **.NET plugins loaded at runtime** — both backend services and Blazor WebAssembly frontends, built from a [template](https://github.com/mdimai666/MyMarsPlugin), uploaded via admin, distributed through the marketplace
- Even Docker management ships this way — as the official **Mars.DockerPlugin**, not core bloat

### Front your way
- Serve content as **Blazor SPA, server-rendered HTML, templates, or pure JSON API**
- Bring React/Vue/Angular or mobile clients against the same endpoints
- Admin panel is a Blazor WebAssembly SPA using the same plugin surface

### Production-minded
- **Job scheduler** (Quartz.NET) — cron, intervals, and per-node timing
- **OpenTelemetry** tracing and metrics with a Prometheus endpoint
- Roles and permissions, SSO/OAuth, structured logging
- Single Docker image or `Mars.exe`; Windows, Linux, macOS

## Quick Start

### Docker

```bash
docker run -d --name mars-app \
  -w /app -p 5005:80 \
  -e "ConnectionStrings__DefaultConnection=Host=host.docker.internal:5432;Database=mars_app;Username=postgres;Password=your_password" \
  mdimai666/mars:latest
```

Then open `http://localhost:5005`.

Compose file and production settings: [docker-compose.yml](https://mdimai666.github.io/Mars/files/docker/docker-compose.yml) · [appsettings.Production.json](https://mdimai666.github.io/Mars/files/docker/appsettings.Production.json)

### From source

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download) or [Visual Studio 2022](https://visualstudio.microsoft.com/vs/community/)

```bash
git clone https://github.com/mdimai666/Mars.git
cd Mars
cp appsettings.json appsettings.Local.json
# Edit appsettings.Local.json with your database connection
dotnet watch run --project src/Mars.WebApp
```

### Download

Grab the latest release from [GitHub Releases](https://github.com/mdimai666/Mars/releases) and run `Mars.exe`.

## Documentation

- [Developer Documentation](https://mdimai666.github.io/Mars/) — guides and API reference
- [Quick Start Guide](https://mdimai666.github.io/Mars/md/QuickStart.md)
- [Plugin Development](https://github.com/mdimai666/MyMarsPlugin) — build and ship your own nodes

## Tech Stack

**.NET 10** / ASP.NET Core · **Blazor** (Server + WebAssembly) · **EF Core** (PostgreSQL, MsSQL, MySQL) · **Quartz.NET** · **Semantic Kernel** · **OpenTelemetry** · **MQTTnet** · Handlebars/Scriban templates

Deploy anywhere: bare metal, Docker, Kubernetes, AWS/Azure/GCP/DigitalOcean.

## Community & Support

- [GitHub](https://github.com/mdimai666/Mars) — bug reports and contributions welcome
- [Website](https://Mars-dotnet.org) — overview and news
- [Documentation](https://mdimai666.github.io/Mars/) — guides and API reference

## License

MIT License — see [LICENSE](./LICENSE)
