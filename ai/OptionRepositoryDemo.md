# IOptionRepository и два обработчика настроек

Эскиз к [плану PostgreSQL First](./DatabaseFirstPlan.md). Это фрагменты C# для
обсуждения. DTO, модели, регистрация DI и реализация вспомогательных сервисов опущены.

В [OptionService.SaveOptionAsync](../src/Mars.Modules/Mars.Options.Host/Services/OptionService.cs)
сейчас есть предварительное чтение через синхронное ожидание, затем Create или Update.
Две одновременные первые записи могут обе выбрать Create. Для сценария «сохранить настройку»
предлагаю одну атомарную операцию по уникальному ключу.

## 1. Контракт хранилища

```csharp
public interface IOptionRepository
{
    Task<T?> GetKey<T>(string key, CancellationToken ct) where T : class;
    Task Save<T>(string key, T value, CancellationToken ct) where T : class;
}
```

Это срез [текущего интерфейса](../src/Mars.Modules/Mars.Options.Abstractions/Repositories/IOptionRepository.cs).
Списки, удаление, чтение по ID и сырой JSON остаются за кадром. При внедрении сначала
добавляем Save. Сохраняем Create и Update для вызовов, которым нужны явный ID,
ошибка дубликата или ошибка отсутствия записи. Контекстом управляет область DI.

## 2. Реализация через EF Core

```csharp
internal sealed class OptionRepository(MarsDbContext db) : IOptionRepository
{
    public async Task<T?> GetKey<T>(string key, CancellationToken ct)
        where T : class
    {
        var json = await db.Options
            .Where(x => x.Key == key)
            .Select(x => x.Value)
            .SingleOrDefaultAsync(ct);

        return json is null ? null : JsonSerializer.Deserialize<T>(json);
    }

    public async Task Save<T>(string key, T value, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(value);

        var id = Guid.NewGuid();
        var type = value.GetType().FullName!;
        var json = JsonSerializer.Serialize(value);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO options (id, key, type, value)
            VALUES ({id}, {key}, {type}, {json})
            ON CONFLICT (key) DO UPDATE
            SET type = EXCLUDED.type,
                value = EXCLUDED.value,
                modified_at = now()
            """, ct);
    }
}
```

LINQ выбирает только JSON. При записи EF передаёт значения как параметры.
[Конфигурация PostgreSQL](../src/Server/Mars.Data.PostgreSQL/Configurations/OptionEntityConfiguration.cs)
задаёт уникальный индекс по Key и значение CreatedAt по умолчанию. Повторное сохранение
сохраняет ID и дату создания. Команда выполняется сразу, без SaveChanges.
Не держим в этом контексте отслеживаемую копию той же настройки.

## 3. Обработчик чтения

```csharp
internal sealed class GetOptionHandler(
    IOptionRepository repository,
    IOptionRegistry registry,
    IOptionCache cache)
{
    public async Task<T> Handle<T>(CancellationToken ct) where T : class, new()
    {
        var key = typeof(T).Name;
        registry.EnsureRegistered(key);

        if (cache.TryGet<T>(out var cached))
            return cached;

        var value = await repository.GetKey<T>(key, ct) ?? new T();
        cache.Set(value);
        return value;
    }
}
```

Здесь отсутствие строки означает настройки по умолчанию. Чтение ничего не записывает
в БД. Перед внедрением сверить поведение с регистрацией значений по умолчанию в Mars.

## 4. Обработчик сохранения

```csharp
internal sealed class SaveOptionHandler(
    IOptionRepository repository,
    IOptionRegistry registry,
    IOptionChangePublisher changes)
{
    public async Task Handle<T>(T value, CancellationToken ct) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        var key = typeof(T).Name;
        registry.EnsureRegistered(key);

        if (value is INormalizableBeforeWriteValue normalizable)
            normalizable.NormalizeBeforeWrite();

        await repository.Save(key, value, ct);
        changes.AfterCommit(value);
    }
}
```

`registry`, `cache` и `changes` — условные имена для обязанностей существующего
OptionService. Их можно оставить внутри сервиса. Отдельная библиотека команд не нужна.

`AfterCommit` обновляет локальный кеш, вызывает зарегистрированный callback,
публикует событие OptionUpdate, сбрасывает FileHostingInfo для SiteSettings
и вызывает OnOptionUpdate. Здесь запись самостоятельная. Если транзакцией владеет
внешний сценарий, он должен отложить эти действия до успешного commit.

## 5. Вызов и границы примера

```csharp
var settings = await getOption.Handle<SiteSettings>(ct);
await saveOption.Handle(editedSettings, ct);
```

Обработчики разрешаются внутри области DI. Долгоживущий OptionService может
сохранить публичный API и создавать область на вызов, как сейчас делает WithRepository.

- В этом варианте побеждает последняя запись. Для обнаружения конфликтов нужна версия.
- В реальном кеше защитить чтение от записи устаревшего результата после сохранения.
  Для редактирования выдавать копию, чтобы ошибка БД не меняла кеш через общую ссылку.
- Проверить первую и повторную запись, параллельное создание, сохранение ID,
  отсутствие уведомлений при ошибке БД и обработку ошибки callback после commit.
