# SOL. Удаление генерируемых метамоделей CMS

Удалить генерируемые CLR-типы `*Mto`, их компиляцию и экспорт C# из API и админки. Для постов использовать существующий `PostQueryModel` и определения полей из каталога CMS. Сохранить привычный синтаксис QueryLang в шаблонах и доступ к полям по имени там, где это поддерживается простым представлением данных. Типы скалярных значений определяет каталог. Хранилище и миграции PostgreSQL, пользовательские метаполя, `FunctionNode`, CLI-скрипты `fn` и C#-автодополнение остаются вне задачи.

## Запуск и передача между сессиями

> SOL, выполни первый незакрытый этап из ai/MetaModelRemovalPlan.md. Прочитай последнюю передачу и замечания Astra. Запусти профильные проверки, обнови план и остановись после одного этапа.

- Astra запускает SOL на первый и каждый последующий этап. После каждого этапа Astra проверяет diff, тесты и критерий готовности. При блокирующих замечаниях Astra передаёт SOL исправления того же этапа. После приёмки Astra запускает SOL на следующий незакрытый этап. После финальной приёмки работа заканчивается.
- Перед правками прочитай `AGENTS.md` и выполни `git status --short`. Сохраняй чужие изменения. Для интеграционных тестов используй одноразовую PostgreSQL 15.
- Отмечай пункты после проверки. В передаче укажи изменённые точки входа, команды и результаты, пропуски и остаток. Если этап не удалось закрыть, оставь проект в собираемом состоянии.

## 1. Зафиксировать контракт и проверить представление результата

- [x] Найди прямых и косвенных потребителей `*Mto`: QueryLang, `AppEntityReadNode`, выражения следующих узлов, Handlebars и Scriban, поставляемые скрипты и плагины, экспорт C# и тесты. Отдельно перечисли вызовы, зависящие от `GetType()` или отражения свойств.
- [x] На одном CMS-типе проверь запрос `ef.Product.Where(price >= 100).Take(10)` с числовым полем и связью с другим постом. Зафиксируй фактические имена и значения полей, порядок элементов и форму результата в обоих шаблонизаторах и при чтении из соседнего узла после `AppEntityReadNode`.
- [x] Проверь на тех же штатных точках входа представление из обычного объекта поста и значений по ключу. Начни со словаря на границе шаблона. Проверь прямое обращение к числу и вложенному полю связи, написание ключей, `null` и сериализацию payload узла. Пробу держи в тестах до переключения приложения. Если какой-либо потребитель требует специального доступа к словарю, укажи точное место и предложи минимальную адаптацию для ревью Astra.

Готово, когда известны проверяемый пользовательский контракт, представление результата и конкретные случаи, где меняется обращение из C# или шаблона.

### Потребители и зависимости от CLR

| Потребитель | Текущая зависимость |
| --- | --- |
| `QueryLangLinqDatabaseQueryHandler.Handle`, `MetaModelTypesLocator.ResolveEntityNameToSourceUri` | Общий каталог связывает имя и URI с созданным типом. Резервный путь QueryLang компилирует определения, видимые текущей роли. После SQL-выборки `PostQueryProjection.BuildProjection` отражает статическое поле `selectExpression` и подставляет сгенерированный тип в обобщённую проекцию. `EfStringQuery.ToList` материализует типизированный список. |
| `MtoRelationMaterializer.FillAsync` | Тип берётся из первой строки через `GetType()`. `GetProperty` читает `<ключ>Id` и находит сеттер навигации. `LoadTargetsAsync` может вызвать `PostQueryProjection.Apply` для типизированного связанного поста. |
| `PostQueryModel.Equals/GetHashCode`, `QueryLangLinqDatabaseQueryHandler.ExecuteUnionExpressions` | Равенство модели и ключ объединения используют `GetType()` вместе с ID. CMS-источники уже отклоняют Union. |
| `AppEntityReadNodeImpl.Execute`, `NodeEntityQueryBuilder` | Строковый и конструкторный режимы сохраняют результат запроса в `Payload` и добавляют URI. Для списка CMS-источников конструктор берёт определения из `PostTypesDict`. Статические источники и наборы их методов идут через каталог сущностей. |
| Следующие узлы | `DynamicNodeMsgWrapper` через `GetProperties`, `GetProperty` и `GetField` читает CLR-свойства для `InputValueResolver.TryResolveRootPath` и `DebugNodeImpl`. `ExpressionRunner` также передаёт значения в Dynamic Expresso с их фактическими типами. `VariableSetNodeImpl` использует обёртку при записи в `msg` и отражение для вложенных свойств контекста. `HttpResponseNodeImpl.Execute` проверяет `GetType().IsPrimitive` и сериализует сложный объект с веб-настройками JSON. |
| Handlebars и Scriban | `MyHandlebarsContextFunctions` и `SiteScribanFunctions.Context` передают результаты `QueryLangProcessing` движкам. Оба движка читают свойства строк и ключи словаря. Scriban использует `MemberRenamer = member => member.Name` для CLR-свойств. `MyHandlebarsHelpBlock` перечисляет определения каталога. `RenderPostContent` в обоих движках принимает ID поста. |
| Поставляемые шаблоны, скрипты и плагины | `src/Mars.WebApp/Res/front_templates/{default,scriban}/pages` используют результаты `ef.post`, их базовые поля и ID. В поставляемых скриптах и исходниках `src/Plugin` ссылок на `*Mto` и экспорт не найдено. `PluginExample` использует свой EF-контекст. AI и CMS-плагины, которые вызывают `IMetaModelTypesLocator`, получают определения типов. |
| Экспорт и обновление каталога | `MainCms` регистрирует действие админки со ссылкой на `GenSourceCodeController.MetaTypesSourceCode`. Контроллер обращается к кэшу исходников `MetaModelTypesLocator` и `MetaEntityTypeProvider`. Отдельных вызовов экспорта в `Mars.WebApiClient` и общих HTTP-контрактах нет. Сервисы типов постов и пользователей вызывают инвалидацию. Каталог используется и валидаторами, формами и материализацией метаполей. |
| Тесты | `Test.Mars.MetaModelGenerator` проверяет исходники, компиляцию и CLR-проекцию. `QueryLangLinqDatabaseQueryHandlerTests` читает скаляры через `dynamic` и связи через `GetType().GetProperty`. `AppEntityReadNodeTests`, `ListPostScenariosTests`, тесты фронтов и E2E покрывают потребителей. `InjectActTests` проверяет действие экспорта. |

### Контракт и проба

[CmsQueryResultContractTests](../tests/Mars.Integration.Tests/Scenarios/QueryLang/CmsQueryResultContractTests.cs) создаёт публичный `Product`, цены от 99 до 110 и связь `related_post` с постом `Target`. Цена 109 оставлена без связи. Запрос возвращает десять строк по возрастанию ID, что при заданных ID даёт цены 100–109. Без `OrderBy` порядок задаёт `cms.query_content` по ID. Handlebars и Scriban перебирают результат как список и выводят `Title`, числовой `price` и `related_post.Title`. Последняя строка выводит `[Item 109|109|none]`.

- Текущий список содержит производные от `PostQueryModel` строки. Узел чтения передаёт его в `Payload` с URI `/Post/Product`. `ExpressionRunner` читает `msg.Payload[0].price + 1` и вложенное свойство связи. HTTP-ответ отдаёт массив с ключами `title`, `price`, `related_postId`, `related_post`. У связанного поста ключ `title`, отсутствующая связь представлена как JSON `null`.
- Проба собирает строки из обычных `PostQueryModel` и значений по ключу. Словарь на границе потребителя содержит `Id`, `Title`, `price`, `related_postId` и `related_post`. Связь содержит обычный `PostQueryModel` или `null`. Подстановка выполнена в тесте на уровне результата обработчика запроса. Штатный `QueryLangProcessing` и обе функции контекста сохраняют синтаксис запроса, точечный доступ и видимый порядок.
- В Nodes работают `(int)msg.Payload[0]["price"] + 1` и `msg.Payload["related_post"].Title`. `DynamicNodeMsgWrapper.GetPropertyValue` пропускает ключи словаря, поэтому простой путь даёт `null`, а `ExpressionRunner` выбрасывает `NodeExecuteException` при записи пути через точку. Для этапа 2 достаточно начать с чтения ключа в обёртке до отражения CLR-членов и проверить доступ к элементу списка и ветку выполнения Dynamic Expresso. Для C# явный доступ к значениям по ключу заменяет `dynamic` и `GetProperty`.
- У пробного HTTP-ответа получается `Title` на верхнем уровне и `title` у вложенного CLR-объекта. Веб-настройки сериализатора применяют camelCase к CLR-свойствам и сохраняют исходные ключи словаря. На этапе 2 адаптация сериализации CMS-строки должна сохранить `title` в HTTP и `Title` в шаблоне, сохранив точное написание пользовательских ключей и `related_postId`. Общую политику сериализации для словарей других узлов менять не требуется.

## 2. Переключить QueryLang, шаблоны и Nodes

- [x] Определяй источник CMS по каталогу, имени и URI. Сохрани разрешение видимых типов, включая типы, доступные через текущий резервный поиск. Для статических источников ядра сохрани существующую работу QueryLang.
- [x] Оставь разбор выражения и выполнение фильтрации, сортировки, пагинации и агрегатов в существующем SQL-пути. Убери генерацию типов и `PostQueryProjection` из рабочего пути CMS. Пустой `FirstOrDefault` возвращает `null`, пустая выборка возвращает список, `Count` и `Any` возвращают скаляры.
- [x] Формируй значения полей по определениям типа. Перенеси заполнение связей с отражения свойств на работу по ключам и ID. Сохрани пакетное чтение целей только для выбранной страницы, существующие ограничения видимости и глубину раскрытия связей. Проверь отсутствующие значения, коллекции, ключи, совпадающие с базовыми полями, и представление ID связи по контракту этапа 1.
- [x] Подключи выбранное представление к Handlebars, Scriban и `AppEntityReadNode`. Проверь `ef.<тип>`, чтение поля и вложенной связи, строковый режим и конструктор узла, доступ к payload следующего узла и его JSON. Замени проверки отражения проверками этих сценариев. Для закрытой цели связи проверь анонимное чтение и чтение с правами.

Готово, когда рабочие запросы, шаблоны и узлы проходят без генерации CLR-типов и PostgreSQL по-прежнему применяет границы страницы до сборки результата.

## 3. Удалить генератор и экспорт C#

- [x] Удали `GenSourceCodeController`, зарегистрированный пункт экспорта C# в админке и ссылки из затронутых контрактов, клиента, тестов и документации. Проверь через обычную точку входа админки, что пункт исчез и соседние действия доступны.
- [x] Удали `Mars.MetaModelGenerator`, его регистрацию и ссылки на проект. Удали оставшиеся интерфейсы компиляции, данные о `*Mto`, кэш скомпилированных моделей и его вызовы. Сохрани обновление каталога после создания, переименования и изменения типа или поля. Убери из решения тесты внутреннего устройства генератора после переноса нужных проверок поведения.
- [x] Проверь прямые ссылки на компилятор и пакеты. Удали зависимости, использовавшиеся только генератором. Проверь сборку `FunctionNode`, CLI `fn` и C#-автодополнения с их зависимостями.

Готово, когда удалены проект генератора, путь компиляции метамоделей, API экспорта и пункт в админке, а `Mars.slnx` собирается.

## 4. Финальная приёмка

- [x] На одноразовой PostgreSQL 15 создай тип с метаполем и связью, прочитай его через QueryLang, шаблоны и Nodes. Измени ключ поля или имя типа и проверь, что новая схема полей видна без перезапуска приложения. Повтори сценарий с закрытой целью связи.
- [x] Собери `Mars.slnx`, прогони `Mars.QueryLang.Tests`, профильные тесты шаблонизаторов и интеграционные тесты CMS, QueryLang и Nodes. Проверь `git diff --check`. Зафиксируй команды и результаты.
- [x] Обнови документацию QueryLang и примеры шаблонов. Укажи новый доступ к значениям для C#-потребителей, использовавших отражение или конкретные `*Mto`. После приёмки отметь задачу в `DatabaseFirstPlan.md`.

Готово, когда все штатные потребители проверены через обычные точки входа, а документация отражает доступ к полям и удаление экспорта.

## Передача работы

### SOL → Astra, этап 1

Контракт зафиксирован в разделе 1. Добавлен один интеграционный тест с реальным CMS-запросом и пробой словаря через Handlebars, Scriban, `AppEntityReadNodeImpl`, `ExpressionRunner` и `HttpResponseNodeImpl`. Подстановка результата обработчика действует в рамках теста.

- `dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build --filter-class '*.CmsQueryResultContractTests' --filter-class '*.AppEntityReadNodeTests' --filter-class '*.QueryLangLinqDatabaseQueryHandlerTests'` — 10 пройдено. Проект перед этим собран запуском с `--no-restore`.
- `dotnet test --project tests/Mars.QueryLang.Tests/Mars.QueryLang.Tests.csproj --no-build` — 35 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Tests/Mars.SiteEngine.Tests.csproj --no-build` — 81 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Integration.Tests/Mars.SiteEngine.Integration.Tests.csproj --no-build --filter-class '*.HandlebarsAppFrontTests' --filter-class '*.ScribanAppFrontTests'` — 21 пройдено.
- `dotnet test --project tests/Mars.Nodes.Tests/Mars.Nodes.Tests.csproj --no-build --filter-class '*.Expressions.*'` — 83 пройдено.
- `git diff --check` и проверка двух новых файлов — замечаний по пробельным символам нет.

Интеграционные тесты использовали одноразовый контейнер `postgres:15-alpine`. Из песочницы Docker API недоступен через `npipe`; интеграционные тесты запущены вне неё. Для этапа 2 остались выбор способа чтения полей в выражениях и сохранение регистра базовых полей в JSON при точных именах ключей в шаблонах. Этап 1 готов к ревью.

### SOL → Astra, этап 2

QueryLang разрешает источники через каталог и при необходимости читает определение по имени из репозитория текущей роли. PostgreSQL применяет фильтры, сортировку, границы страницы и терминальные операции. Из выбранных строк собирается `PostQueryRow`. В C# типизированный пост доступен через `Post`, метаполя через `Fields`. Узел удаления получает `IHasId` или `IEnumerable<IHasId>`. Для `Post.<тип>` навигация загружается на один шаг. ID связей берутся из сохранённого `ModelId` и загружаются пакетно по цели. PostgreSQL скрывает недоступную связь и её ID. Связь с пользователем возвращает публичные поля автора из `PostQueryAuthor`.

Handlebars, Scriban и оба режима `AppEntityReadNode` читают результат через существующие точки входа. Регрессия проверяет `ef.Product`, `Title`, точные имена метаполей, `msg.price`, `msg.Payload.price`, вложенное поле, `msg.Payload[0].price + 1` и вложенную связь после индекса. Синтаксис чтения сохранён. Для подстановки полей в Nodes строка предоставляет чтение по ключу. Запись в поля бывшего CLR-объекта через свойства payload теперь требует сформировать отдельный объект сообщения. JSON использует camelCase для базовых полей и точное написание ключей CMS, включая `related_postId`. Если метаключ `title` совпадает с именем базового JSON-поля, HTTP возвращает один ключ с заголовком поста. Значение метаполя `title` доступно в шаблонах, Nodes и через `Fields`. Алиас `<ключ>Id` уступает точному имени метаполя при коллизии с данными старой схемы.

- `dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build --filter-class '*.CmsQueryResultContractTests' --filter-class '*.CmsQueryScalarValueTests' --filter-class '*.QueryLangLinqDatabaseQueryHandlerTests' --filter-class '*.AppEntityReadNodeTests' --filter-class '*.AppEntityDeleteNodeTests' --filter-class '*.ListPostScenariosTests'` — 22 пройдено. Включены десять сценариев чтения типизированных значений, перенесённых из проекта генератора.
- `dotnet test --project tests/Mars.QueryLang.Tests/Mars.QueryLang.Tests.csproj --no-build` — 35 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Tests/Mars.SiteEngine.Tests.csproj --no-build` — 81 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Integration.Tests/Mars.SiteEngine.Integration.Tests.csproj --no-build --filter-class '*.HandlebarsAppFrontTests' --filter-class '*.ScribanAppFrontTests'` — 21 пройдено.
- `dotnet test --project tests/Mars.Nodes.Tests/Mars.Nodes.Tests.csproj --no-build --filter-class '*.Expressions.*'` — 83 пройдено.
- `git diff --check` и проверка пробелов и окончаний строк новых файлов — замечаний нет.

Каждый профильный проект собран с `dotnet build --no-restore`. Интеграционные тесты использовали одноразовый `postgres:15-alpine`. Для этапа 3 остаются генератор, API экспорта, пункт админки и каталог компиляции. Рабочий путь QueryLang уже использует `IPostQueryRelationMaterializer` и `PostQueryRow`.

Ручной сценарий в прежнем проекте генератора также проходит через новый результат. Команда `dotnet test --project tests/Test.Mars.MetaModelGenerator/Test.Mars.MetaModelGenerator.csproj --no-build --filter-class '*.ModelEfRequestManualTests'` — 1 пройден.

### SOL → Astra, этап 3

Из решения и запуска хоста удалены `Mars.MetaModelGenerator` и его тестовый проект. Удалены CLR-проекция, интерфейсы компиляции, кэш сборок и исходников, API экспорта и регистрация пункта в Action Center. Список действий проверяется тем же клиентским методом `Client.Act.List()`, который использует админка. Пункт выгрузки Feedback и действие создания шаблона представлены в этом списке. Десять тестов типов значений работают в `Mars.Integration.Tests`, а строковая фильтрация и терминальные операции остаются под отдельными сценариями QueryLang.

Публичный каталог CMS загружает единый снимок с индексами по имени и ID. Вызовы каталога из синхронных валидаторов и шаблонов используют ту же загрузку, что и асинхронный QueryLang. Добавлен сценарий создания типа и изменения имени, ключа и типа поля через HTTP API без явной инвалидации из теста. Исключены вызовы обновления каталога постов при изменении пользовательских типов. Бенчмарки и общие тестовые фикстуры переключены на инвалидацию каталога постов.

`Microsoft.CodeAnalysis.CSharp.Scripting` используется в `FunctionNode` и `fn`, а Roslyn Workspaces в C#-автодополнении и в зависимостях EF Core Design. Эти ссылки сохранены. В свежем `Mars.deps.json` и выходной папке Debug отсутствует сборка генератора.

- `dotnet build Mars.slnx --no-restore` — финальная сборка без ошибок и предупреждений. Для восстановления использован `dotnet restore Mars.slnx --source <локальный-кэш> --packages <локальный-кэш> -p:NuGetAudit=false` под профилем запуска Docker-тестов. Так пути к статическим ресурсам в манифесте доступны процессу тестов.
- `dotnet test --project tests/Mars.WebApiClient.Integration.Tests/Mars.WebApiClient.Integration.Tests.csproj --no-build --filter-method '*.List_CmsActions_ExcludesRetiredCodeExport' --filter-method '*.Inject_LinkCommand_ReturnsWarningResult'` — 2 пройдено. Старый URL возвращает HTTP 404. Остальные проверенные действия зарегистрированы, Excel Feedback проверен отдельно.
- `dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build --filter-class '*.UpdatePostTypeTests' --filter-class '*.CmsQueryResultContractTests' --filter-class '*.CmsQueryScalarValueTests' --filter-class '*.QueryLangLinqDatabaseQueryHandlerTests' --filter-class '*.AppEntityReadNodeTests' --filter-class '*.AppEntityDeleteNodeTests' --filter-class '*.ListPostScenariosTests' --filter-class '*.GetFeedbackTests'` — 39 пройдено.
- `dotnet test --project tests/Mars.Nodes.Tests/Mars.Nodes.Tests.csproj --no-build --filter-class '*.FunctionNodeTests' --filter-class '*.InlineFunctionNodeTests'` — 11 пройдено.
- `dotnet test --project tests/Mars.CommandLine.Scripting.Tests/Mars.CommandLine.Scripting.Tests.csproj --no-build` — 23 пройдено.
- `dotnet test --project tests/Mars.CodeCompletion.Tests/Mars.CodeCompletion.Tests.csproj --no-build` — 32 пройдено.

Интеграции прошли на одноразовой PostgreSQL 15. Замечаний по `git diff --check` нет. Этап 4 остаётся открытым.

### SOL → Astra, этап 4

`CmsQueryResultContractTests` создаёт тип через `IPostTypeService` и прогревает QueryLang, Handlebars, Scriban и оба режима `AppEntityReadNode`. В том же хосте тест меняет ключ `price` на `sale_price` через сервис. Повторное чтение возвращает прежние строки, значения и связи под новым ключом. В C#-результате и HTTP JSON старого ключа больше нет. Запрос с условием по `price` отклоняется. Тест прав связи с Feedback входит в набор QueryLang.

Удалены оставшиеся неиспользуемые интерфейсы Mto. Правила проверки ключей метаполей сохранены. [Документация QueryLang](../docs/dev_docs/AppFront/Handlebars/Expressions.md#querylang-для-cms) содержит примеры `ef` для Handlebars и Scriban, чтение через `Post` и `Fields`, контракт результата только для чтения и правило JSON при коллизии `title`.

- `dotnet build Mars.slnx --no-restore` — сборка успешна. Остались пять прежних предупреждений в тестах.
- `dotnet test --project tests/Mars.QueryLang.Tests/Mars.QueryLang.Tests.csproj --no-build` — 35 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Tests/Mars.SiteEngine.Tests.csproj --no-build` — 81 пройдено.
- `dotnet test --project tests/Mars.Nodes.Tests/Mars.Nodes.Tests.csproj --no-build --filter-class '*.Expressions.*'` — 83 пройдено.
- `dotnet test --project tests/Mars.Server.Tests/Mars.Server.Tests.csproj --no-build --filter-class '*.MetaFieldsDuplicateQueryValidatorTests'` — 19 пройдено.
- `dotnet test --project tests/Mars.Integration.Tests/Mars.Integration.Tests.csproj --no-build --filter-class '*.CmsQueryResultContractTests' --filter-class '*.CmsQueryScalarValueTests' --filter-class '*.QueryLangLinqDatabaseQueryHandlerTests' --filter-class '*.AppEntityReadNodeTests' --filter-class '*.AppEntityDeleteNodeTests' --filter-class '*.ListPostScenariosTests' --filter-class '*.UpdatePostTypeTests' --filter-class '*.GetFeedbackTests'` — 39 пройдено.
- `dotnet test --project tests/Mars.SiteEngine.Integration.Tests/Mars.SiteEngine.Integration.Tests.csproj --no-build --filter-class '*.HandlebarsAppFrontTests' --filter-class '*.ScribanAppFrontTests'` — 21 пройдено.
- `dotnet test --project tests/Mars.WebApiClient.Integration.Tests/Mars.WebApiClient.Integration.Tests.csproj --no-build --filter-method '*.List_CmsActions_ExcludesRetiredCodeExport' --filter-method '*.Inject_LinkCommand_ReturnsWarningResult'` — 2 пройдено.
- `git diff --check` — замечаний нет.

Интеграционные проверки выполнены на одноразовой PostgreSQL 15. Старый API экспорта возвращает 404, действие отсутствует в Action Center. Задача отмечена в [DatabaseFirstPlan.md](DatabaseFirstPlan.md#удаление-marsmetamodelgenerator).
