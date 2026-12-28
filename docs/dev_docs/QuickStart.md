<!-- Title: Быстрый старт -->
<!-- Order: 1 -->


# Быстрый старт

## Чистая установка PostgreSQL 15

Для этой версии нужна пустая БД. Существующие базы со старой схемой оставьте без изменений.
В отдельном кластере или с новыми именами выполните через psql от администратора следующие команды.
Команда `\password` запросит пароль интерактивно.

```sql
CREATE ROLE mars_owner NOLOGIN;
CREATE ROLE mars_migrator LOGIN NOINHERIT;
CREATE ROLE mars_runtime LOGIN;
GRANT mars_owner TO mars_migrator;
\password mars_migrator
\password mars_runtime
CREATE DATABASE mars OWNER mars_owner;
```

Для второй установки выберите другое имя БД и отдельные роли для изоляции сайтов.
Если Docker уже создал пустую БД, назначьте владельца командой
`ALTER DATABASE mars OWNER TO mars_owner` вместо создания БД. Не используйте суперпользователя контейнера для приложения.

1. Запустите `dotnet run --project src/Mars.WebApp` с .NET 10 или контейнер Mars. Ограничьте доступ к мастеру до завершения установки.
2. На странице `/setup/database` задайте хост, порт, БД и рабочий логин `mars_runtime`. Для установки укажите `mars_migrator`, его пароль и роль `mars_owner`. Проверка подключения использует рабочий логин. Кнопка «Далее» применяет схему под ролью владельца.
3. Укажите сайт и администратора. Мастер сохраняет рабочую строку подключения и `AppDatabaseMigrationOptions:AutoMigrate=false` в `appsettings.Local.json` либо конфиг тома Docker. Ограничьте права чтения файла, поскольку там есть параметры первого администратора. Учётные данные мигратора в файл не попадают.
4. Нажмите «Запустить Mars». Приложение создаст роли Identity, пользователя, тип `post`, начальную запись `helloworld`, меню и тип категорий. После перезапуска проверьте `/dev/Login` и список записей. Для проверки из psql под рабочим логином выполните `SELECT cms.read_post(NULL, NULL, 'post', 'helloworld');`.

### Порядок установки и версии

- `MarsDatabaseInstaller` сначала выполняет EF Core `InitialCore` и ведёт `public."__EFMigrationsHistory"`. Identity, опции и значения полей пользователей находятся в `core`. Таблицы Media `public.files`, `public.media_folders` и общие определения и счётчики `public.meta_fields`, `public.meta_sequences` создаются на том же шаге.
- Затем установщик применяет встроенные файлы `Mars.Data.PostgreSQL/CmsMigrations/NNN_Name.sql` в порядке имён. Начальная версия — `001_Initial`. Новые изменения добавляйте отдельным файлом. Запись в `cms.schema_migrations`, SQL, межсхемные FK и выдача прав выполняются в транзакции под блокировкой. Повторное применение пропускает установленные версии. После ошибки исправьте причину и повторите установку. Одного `dotnet ef database update` достаточно только для ядра.
- Владелец вызывает `CALL cms.grant_runtime_access('mars_runtime')`. Рабочая роль получает вызов разрешённых функций CMS, операции ядра и Media. RLS ограничивает общие таблицы метаданных строками пользователей. Доступ к таблицам CMS и внутренним функциям закрыт. Для диагностики истории миграций используйте владельца.
- Плагины запускают свои миграции после начального заполнения ядра и CMS. Для установки PluginExample запустите приложение один раз с `ConnectionStrings__MigrationConnection` из защищённого окружения. Плагин создаёт схему `"PackageName.PluginExample"`, FK на `core.users` и выдаёт рабочей роли доступ к новостям и чтению истории плагина. Удалите переменную и перезапустите приложение. Другие плагины должны выдавать права на собственные объекты в своих миграциях.

Минимальный пример [Product.sql](Product.sql) выполняется один раз в заполненной тестовой БД под доверенным рабочим логином. Он берёт ID администратора, создаёт тип `product` с десятичным полем `price` и товар `tea`, возвращает карточку с ценой 12.50. Изменения сохраняются. Для пробного запуска оберните файл в `BEGIN` и `ROLLBACK`.

## Docker compose

Готовый [docker-compose.yml](https://mdimai666.github.io/Mars/files/docker/docker-compose.yml): PostgreSQL + Mars.

```
docker compose up -d
```

- **Первый запуск без конфигурации** — поднимется мастер настройки: откройте
  `http://localhost:5004/setup` и пройдите шаги (БД → сайт → администратор).
  Результат сохранится в `./config/appsettings.Production.json`, дальше приложение стартует сразу.
- **Установка без мастера** — в compose есть закомментированный блок `environment`:
  задайте connection string, администратора и стартовый шаблон фронта и раскомментируйте.
  Если задан connection string, мастер не запускается — установка полностью автоматическая.

Пример готового конфига —
[appsettings.Production.json](https://mdimai666.github.io/Mars/files/docker/appsettings.Production.json)
(его можно примонтировать вместо `./config`, тогда мастер тоже не запускается).

> Пока установка не завершена, веб-интерфейс доступен без авторизации — не выставляйте порт наружу до первой настройки.

## Docker run: пробный запуск

Быстро посмотреть Mars без сохранения данных (конфиг и файлы живут в контейнере):
```
docker run -d --name mars-try -p 5005:80 mdimai666/mars:latest
```
Конфигурации нет, поэтому при первом старте поднимется **мастер настройки** — откройте `http://localhost:5005/setup`.

## Docker run: запуск с мастером настройки

Мастер (как в WordPress): БД → настройки сайта → администратор → готово.
Результат сохраняется в `./config/appsettings.Production.json`, при следующих запусках приложение стартует сразу:
```
docker run -d --name mars -p 5005:80 -v "$(pwd)/config:/app/config" -v "$(pwd)/data:/app/data" -v "$(pwd)/upload:/app/wwwroot/upload" -v "$(pwd)/data-protection-keys:/app/.aspnet/DataProtection-Keys" mdimai666/mars:latest
```

## Автоматическая установка через переменные окружения

Передайте через хранилище секретов две строки для одной БД. В `ConnectionStrings__DefaultConnection` укажите `Username=mars_runtime`, в `ConnectionStrings__MigrationConnection` — `Username=mars_migrator;Options=-c role=mars_owner`. Задайте параметры администратора. При первом запуске установите `AppDatabaseMigrationOptions__AutoMigrate=true`. После установки удалите подключение мигратора из окружения и задайте `AppDatabaseMigrationOptions__AutoMigrate=false`. Для обновления схемы повторите запуск с мигратором.

| Переменная | Назначение |
|---|---|
| `ConnectionStrings__DefaultConnection` | подключение к PostgreSQL; наличие отключает мастер |
| `Setup__AdminEmail`, `Setup__AdminPassword`, `Setup__AdminFirstName` | первый администратор |
| `Setup__SiteUrl`, `Setup__SiteName`, `Setup__SiteDescription` | настройки сайта |
| `Setup__FrontChoice` | стартовый шаблон фронта: `default`, `landing` |
| `Logging__LogLevel__Default` | уровень логирования |
| `MARS_SETUP_WIZARD=0` | принудительно отключить мастер настройки |

## База данных на хосте (host.docker.internal)

Если Mars работает в контейнере, а PostgreSQL — прямо на хост-машине, в строке подключения
(в переменной окружения или в мастере настройки) вместо `localhost` указывайте
`host.docker.internal` — из контейнера `localhost` это сам контейнер, а не хост:
```
Host=host.docker.internal;Port=5432;Database=mars;Username=mars_runtime;Password=<пароль>
```

Нюансы:
- **Docker Desktop (Windows/macOS)** — `host.docker.internal` работает из коробки.
- **Linux** — адрес нужно добавить явно:
  - `docker run`: `--add-host=host.docker.internal:host-gateway`
  - docker compose:
    ```
    services:
      mars-app:
        extra_hosts:
          - "host.docker.internal:host-gateway"
    ```
- PostgreSQL на хосте должен принимать подключения не только с localhost:
  `listen_addresses = '*'` в `postgresql.conf` и правило в `pg_hba.conf`,
  разрешающее подсеть Docker-моста (например `host all all 0.0.0.0/0 scram-sha-256`).

Описание создаваемых файлов можно посмотреть [здесь](md/Structure/MarsFilesStructure.md)
