# Оптимизация грида PostgreSQL-first

Контрольный EF/EAV — `0b5c6f55`. Для сравнения использован
[повторный замер этапа 11](./DatabaseFirstStage11.md#повторный-прогон)
на PostgreSQL 15.19. Стенд, данные, параметры HTTP-запроса и настройки
планировщика сохранены. Изменения последовательно применялись к тестовой
БД PostgreSQL-first. Планы ниже сняты с вложенных запросов
`cms.read_post_grid` через `auto_explain` с `ANALYZE` и `BUFFERS`.
Время вложенного запроса входит во время вызывающего запроса.

## Общий отбор страницы и счётчика

Три набора совпадений и итоговый набор `eligible` материализованы.
Функции вычислили фильтры один раз. Страница и счётчик прочитали одни и
те же 3 444 строки. Проверочный запрос вернул 20 строк. План всё ещё
повторно сканировал готовый набор производителей внутри semi join.

~~~text
duration: 17216.417 ms
  Buffers: shared hit=474318 read=3268, temp read=2982 written=3264
  CTE filter_3
    Function Scan on read_post_filter_matches matches_2 (actual rows=10000 loops=1)
  CTE eligible
    Nested Loop Semi Join (actual rows=3444 loops=1)
      Rows Removed by Join Filter: 317073039
      CTE Scan on filter_3 (actual rows=9481 loops=33443)
  CTE Scan on eligible (actual rows=3444 loops=1)
  CTE Scan on eligible eligible_1 (actual rows=3444 loops=1)
~~~

На 100 000 товаров HTTP p95 из 20 запросов составил 19 731,13 мс.
На запрос пришлось в среднем 4,95 SQL-команды, включая 1,95 сброса
соединения. Отпечаток страницы, метаколонок и счётчика совпал с EF/EAV.

## Прямые предикаты

Границы одиночных числовых полей и дат проверяются в одном соединении с
типизированной таблицей. Каждый элемент списка по-прежнему может
удовлетворять своей границе. Для оператора `in` по ссылкам на CMS-посты
проверка видимости выполняется для переданных целей, затем PostgreSQL
отбирает ссылки в физической таблице. Остальные формы фильтров проходят
через прежний обработчик.

~~~text
duration: 151.869 ms
  Buffers: shared hit=42938 read=516
  CTE eligible
    Nested Loop (actual rows=3444 loops=1)
      Hash Semi Join (actual rows=10000 loops=1)
        Bitmap Heap Scan on post_reference_values stored (actual rows=10000 loops=1)
          Bitmap Index Scan on ix_post_reference_values_target (actual rows=10211 loops=1)
      Index Scan on the extension table (loops=10000)
        Filter: (price >= 200 AND price <= 500)
  CTE Scan on eligible (actual rows=3444 loops=1)
  CTE Scan on eligible eligible_1 (actual rows=3444 loops=1)
~~~

HTTP p95 из 20 запросов составил 55,38 мс на 1 000 товаров и 177,46 мс
на 100 000 товаров. На запрос пришлось 5 SQL-команд и 2 сброса соединения
на обоих объёмах. Обе выборки совпали с EF/EAV.

## Сборка JSONB

После прямых предикатов отдельный внутренний план сборки строк с
метаколонками всё ещё показал 47,08 мс на 1 000 товаров и 65,79 мс
на 100 000. На странице из 20 строк со значениями трёх полей внутренний
`GroupAggregate` для ячеек выполнялся 60 раз, а внешняя агрегация
метаколонок — 20 раз. Материализация `cells` и `grid` вычисляет
обе группы один раз до присоединения к строкам страницы.

~~~text
duration: 14.193 ms (1 000 товаров)
  CTE cells
    GroupAggregate (actual rows=60 loops=1)
  CTE grid
    GroupAggregate (actual rows=20 loops=1)
~~~

После изменения внутренний план сборки строк занял 14,19 мс на 1 000,
28,20 мс на 10 000 и 31,87 мс на 100 000 товаров.

## Итоговая серия HTTP

По 5 прогревочных и 100 последовательных запросов на каждый объём.
У PostgreSQL-first в каждом запросе 5 SQL-команд, в том числе 2 сброса
соединения. У EF/EAV в контрольном прогоне 10 команд и 5 сбросов.

| Товары | EF/EAV, p95, мс | PostgreSQL-first, p95, мс | Совпадений | Строк на странице |
|---:|---:|---:|---:|---:|
| 1 000 | 51,77 | 30,83 | 34 | 20 |
| 10 000 | 67,20 | 36,61 | 344 | 20 |
| 100 000 | 378,01 | 133,30 | 3 444 | 20 |

Сопоставлены идентификаторы и порядок строк, три метаколонки и полный
счётчик. Отпечатки совпали на всех трёх объёмах. Для повторения HTTP-замера
используйте [сценарий этапа 11](./DatabaseFirstStage11.md#воспроизведение).
Для вложенного плана подайте [stage11_grid_profile.sql](./stage11_grid_profile.sql)
на вход `psql` в заполненной тестовой БД. Скрипт включает `auto_explain`
на время своего соединения.

Изменение включено в миграцию [002_GridSelection.sql](../../src/Server/Mars.Data.PostgreSQL/CmsMigrations/002_GridSelection.sql).
Прошли 35 интеграционных тестов без пропусков в классах
`ListPostGridFilterTests`, `CmsPostReadTests`, `CmsSqlBoundaryTests`
и `PostgreSqlContainerTests`.
При запуске Mars на тестовой БД с `001_Initial` автоматически применена
`002_GridSelection`. Все 1 000 товаров сохранились, а сетка показала
тот же отпечаток в повторной серии из 20 запросов.
