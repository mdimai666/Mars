# Expressions

## Расширенные выражения добавляемые в плагине Марса

Для просмотра подобной информации в процессе создания шаблона можно воспользоваться командой `{{#help}}`, которая выведет список доступных хелперов и их описание.

Исходный код можно посмотреть [здесь](https://github.com/mdimai666/Mars/blob/master/src/Mars.Modules/Mars.SiteEngine.Handlebars/HandlebarsFunc/MyHandlebars.cs)

| Helper Name         | Type   | Example                                                   | Description |
|---------------------|--------|------------------------------------------------------------|-------------|
| date                | Inline | `{{#date @DateTime}}`                                     | Formats a DateTime or DateTimeOffset to a short date string. |
| dateFormat          | Inline | `{{#dateFormat @DateTime "yyyy-MM-dd HH:mm"}}`            | Formats a DateTime or DateTimeOffset according to the specified format string. |
| encode              | Inline | `{{#encode @text}}`                                       | Encodes the text for HTML output, escaping special characters. |
| help                | Inline | `{{#help}}`                                               | Displays information about available helpers. |
| L                   | Inline | `{{#L @string_key values[]?}}`                            | Localization helper. Returns localized string by key. If values are provided, they will be used for formatting the string. |
| lookup              | Inline | *(example missing)*                                       | *(description missing)* |
| nl2br               | Inline | `{{#nl2br @text}}`                                        | Converts newlines in the text to `<br>` tags. |
| parsedateandformat  | Inline | `{{#parsedateandformat @string @parseformat @outformat}}` | Parse string to date and formats it to a short date string. |
| raw_block           | Inline | `{{#raw_block @block_name}}`                              | Выводит содержимое блока с именем `block_name`. Блоки регистрируются в `WebSiteTemplate.Parts`. |
| striphtml           | Inline | `{{#striphtml @html}}`                                    | Strips HTML tags from the text. |
| text_ellipsis       | Inline | `{{#text_ellipsis @string @count?}}`                      | Truncates the text to the specified character count, adding an ellipsis if necessary. |
| text_excerpt        | Inline | `{{#text_excerpt @string @count?}}`                       | Generates an excerpt from the text, stripping HTML and truncating to the specified character count. |
| ToHumanizedSize     | Inline | `{{#ToHumanizedSize @size}}`                              | Converts a size in bytes to a human-readable format. |
| tojson              | Inline | `{{#tojson @object}}`                                     | Serializes an object to JSON format. |
| youtubeId           | Inline | `{{#youtubeId @url}}`                                     | Extracts the YouTube video ID from a YouTube URL. |
| !mobile             | Block  | `{{#!mobile}}...{{/!mobile}}`                             | Печатает содержимое в блоке если запрос **НЕ** с мобильного устройства. |
| and                 | Block  | `{{#and @args[]}}`                                        | Conditionally renders if all arguments are truthy. |
| Contains            | Block  | `{{#contains @source @item}}`                             | Conditionally renders if the source contains the item. |
| context             | Block  | `{{#context @key? @cache?="10m"}}...{{/context}}`         | Контекстный блок. Позволяет использовать контекстные данные. При указании ключа данные кэшируются на заданное время. |
| eq                  | Block  | `{{#eq @left @right}}`                                    | Conditionally renders if left == right. |
| eqstr               | Block  | `{{#eqstr @left @right}}`                                 | Conditionally renders if left == right (as strings). |
| for                 | Block  | `{{#for @start @end @step?}}`                             | Iterates from start to end. |
| gt                  | Block  | `{{#gt @left @right}}`                                    | Conditionally renders if left > right. |
| gte                 | Block  | `{{#gte @left @right}}`                                   | Conditionally renders if left >= right. |
| if_divided_by       | Block  | *(example missing)*                                       | *(description missing)* |
| iff                 | Block  | `{{#iff 'x>y'}}...{{/iff}}`                               | Условный блок. Выполняет содержимое, если условие истинно. Условие должно быть в кавычках. |
| IsEmpty             | Block  | `{{#isEmpty @value}}`                                     | Conditionally renders if the value is empty (null, empty string, empty collection). |
| lt                  | Block  | `{{#lt @left @right}}`                                    | Conditionally renders if left < right. |
| lte                 | Block  | `{{#lte @left @right}}`                                   | Conditionally renders if left <= right. |
| mobile              | Block  | `{{#mobile}}...{{/mobile}}`                               | Печатает содержимое в блоке если запрос с мобильного устройства. |
| neq                 | Block  | `{{#neq @left @right}}`                                   | Conditionally renders if left != right. |
| neqstr              | Block  | `{{#neqstr @left @right}}`                                | Conditionally renders if left != right (as strings). |
| or                  | Block  | `{{#or @args[]}}`                                         | Conditionally renders if any argument is truthy. |
| with                | Block  | *(example missing)*                                       | *(description missing)* |

## QueryLang для CMS

```hbs
{{#context}}
products = ef.Product.Where(price >= 100).OrderBy(price).Take(10)
post = ef.post.FirstOrDefault(Slug == Slug)
total = ef.post.Count()
paginator = Paginator(total, 10)
offset == paginator.Skip
posts = ef.post.OrderByDescending(CreatedAt).Skip(offset).Take(10)
{{/context}}
{{#each products}}
  {{Title}} — {{price}}{{#if related_post}} ({{related_post.Title}}){{/if}}
{{/each}}
```

В Scriban запрос выполняет функция `context`.

```scriban
{{ context 'products = ef.Product.Where(price >= 100).OrderBy(price).Take(10)' }}
{{ for product in products }}
  {{ product.Title }} — {{ product.price }}{{ if product.related_post }} ({{ product.related_post.Title }}){{ end }}
{{ end }}
```

В шаблонах используйте `Title` для заголовка и точные ключи из определения типа для метаполей.
`AppEntityReadNode` принимает выражение `Product.Where(price >= 100).Take(10)` без префикса
`ef.`. В следующем узле доступно `msg.Payload[0].price`.

PostgreSQL фильтрует, сортирует и ограничивает строки до загрузки моделей.
В `Where` можно сравнить поле с литералом или переменной контекста
(`==`, `!=`, `>`, `>=`, `<`, `<=`) и проверить подстроку через
`Title.Contains("текст")`. Допустимы формы `Title == "текст"`,
`post.Title == "текст"` и `p => p.Title == "текст"`. Несколько вызовов
`Where` объединяются по И. В примере правый `Slug` приходит из URL.
Сравнение slug поста выполняется без учёта регистра.

Для постов доступны скалярные системные поля и `PostType.TypeName`.
Именованный тип постов также поддерживает одиночные строковые, числовые,
логические поля и поля даты. У прочих CMS-источников набор полей определяется
операцией чтения. Недоступное поле приводит к ошибке запроса.

Цепочка допускает одну сортировку (`OrderBy` или `OrderByDescending`),
один `Skip` и один `Take` в таком порядке. При равных значениях сортировки
порядок определяется ID. По умолчанию возвращается до 20 строк.
`Take(0)` возвращает пустой список. Допустимый диапазон `Take` — от 0
до 100, для `Skip` подходит неотрицательное целое число. Завершающий
`ToList()` можно опустить.

`FirstOrDefault` возвращает одну модель или `null`. `Count` и `Any`
возвращают скаляр по всей отфильтрованной выборке и не сочетаются с пагинацией.
Все три метода принимают необязательное условие в синтаксисе `Where`.
Чтобы получить первую строку страницы с условием, укажите `Where` перед
`Skip` и завершите цепочку вызовом `FirstOrDefault()`.

`GroupBy`, `Join`, `Union`, `DistinctBy`, `Select`, `Table` и другие
операции за пределами этого набора вызывают ошибку в CMS-запросах. Для сложных
сценариев используйте Nodes. Источники ядра и Media используют прежний набор
операций QueryLang.

### Результат именованного типа в C#

Для именованного типа CMS `IQueryLangLinqDatabaseQueryHandler` возвращает `PostQueryRow` или список таких строк.
Типизированные поля поста доступны через `Post`, а метаполя через `Fields` по исходным ключам.
Для ссылки `related_post` идентификатор доступен по ключу `related_postId`.

```csharp
using Mars.Cms.Abstractions.Dto.Posts;

if (await queryLang.Handle("Product.FirstOrDefault(price >= 100)", new(), cancellationToken)
    is PostQueryRow product)
{
    var title = product.Post.Title;
    var price = product.Fields["price"];
}
```

Результат запроса предназначен для чтения. Для преобразования данных в следующем узле
сформируйте новый payload. Генерация CLR-моделей CMS и экспорт C# из API и админки удалены.

В JSON от `HttpResponseNode` базовое свойство `Title` записывается как `title`, а ключи
метаполей сохраняют регистр. При коллизии метаполя `title` с заголовком поста JSON содержит
заголовок. Метаполе `title` остаётся доступно по точному ключу в шаблонах, Nodes и `Fields`.

## Context Block

Этот блок позволяет запрашивать данные

Sample
```hbs
{{#context}}
posts = ef.myType.Where(post.pinned==true).Take(3)
x == 1 + 1
sum == x*2
request = Req("GET", "http://localhost:5003/api/posts")
{{/context}}
```

Доступные команды
1. x == 2 - два знака '==' вызов c# выражения или присваивание константы
2. x = @Function - вызов зарегестрированной функции

## Registered #context functions

Встроенные функции [Исходник](https://github.com/mdimai666/Mars/blob/master/src/Mars.Modules/Mars.SiteEngine/Templators/TemplatorRegisterFunctions.cs)

| Helper Name  | Example                                                  | Description |
|--------------|----------------------------------------------------------|-------------|
| Paginator    | `x = Paginator(@page?, total, pageSize)`                | Создает объект пагинатора для управления постраничным выводом данных. Если `@page?` не передан, то пытается прочитать `_req.Query["page"] ?? 1`. |
| Req          | `x = Req("GET", "https://example.com/api/data", @postData?)` | Выполняет HTTP-запрос. |
| Node         | `x = Node(callNodeName, payload? = null)`               | Вызов ноды CallNode с именем `nodeName` и передача ей необязательного параметра `payload`. Возвращает результат выполнения ноды. |
