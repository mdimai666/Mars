using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Core.Extensions;
using Mars.Core.Utils;
using Mars.Data.Constants;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.MetaFields;
using Mars.Data.Repositories.Mappings;

namespace Mars.Data.Repositories;

public static class MetaValuesTools
{
    public static void ModifyMetaValues<TValue>(
        MarsDbContext _marsDbContext,
        ICollection<TValue> existMetaFields,
        IReadOnlyCollection<ModifyMetaValueDetailQuery> modifyMetaFields,
        DateTimeOffset modifiedAt)
        where TValue : MetaValueBase, new()
    {
        if (existMetaFields.Count == 0 && modifyMetaFields.Count == 0)
        {
            return;
        }

        var metaDiff = DiffList.FindDifferencesBy(existMetaFields.ToList(), modifyMetaFields.ToEntity<TValue>().ToList(), s => s.Id);

        //TODO: сделать проверку что Для каждого MetaField есть только один MetaValue

        var queryDict = modifyMetaFields.ToDictionary(s => s.Id);

        // денормализация: для Select-значений string_short несёт Key варианта
        Dictionary<Guid, List<MetaFieldVariant>>? selectVariants = null;
        Dictionary<Guid, List<MetaFieldVariant>> GetSelectVariants()
        {
            if (selectVariants is not null) return selectVariants;
            var fieldIds = modifyMetaFields.Select(q => q.MetaFieldId).Distinct().ToList();
            selectVariants = typeof(TValue) == typeof(PostMetaValueEntity)
                ? _marsDbContext.MetaFields.Where(f => fieldIds.Contains(f.Id) && f.Type == EMetaFieldType.Select)
                    .ToDictionary(f => f.Id, f => f.Variants)
                : _marsDbContext.NonPostMetaFields.Where(f => fieldIds.Contains(f.Id) && f.Type == EMetaFieldType.Select)
                    .ToDictionary(f => f.Id, f => f.Variants);
            return selectVariants;
        }

        void ApplyVariantKey(MetaValueBase value)
        {
            if (value.Type != EMetaFieldType.Select) return;

            string? key = null;
            if (value.VariantId is Guid variantId
                && GetSelectVariants().TryGetValue(value.MetaFieldId, out var variants))
            {
                key = variants.FirstOrDefault(x => x.Id == variantId)?.Key;
            }
            value.StringShort = key?.Left(EntityDefaultConstants.DefaultShortValueMaxLength);
        }

        if (metaDiff.HasChanges)
        {
            foreach (var item in metaDiff.ToRemove)
            {
                existMetaFields.Remove(item);
                _marsDbContext.Set<TValue>().Remove(item);
            }
            foreach (var item in metaDiff.ToAdd)
            {
                var q = queryDict[item.Id];
                item.CreatedAt = modifiedAt;
                item.ModifiedAt = null;
                item.MetaFieldId = q.MetaFieldId;
                ApplyVariantKey(item);
                _marsDbContext.Set<TValue>().Add(item);
                existMetaFields.Add(item);
            }
        }
        foreach (var item in existMetaFields.Except(metaDiff.ToRemove).Except(metaDiff.ToAdd))
        {
            var q = queryDict[item.Id];
            var qe = q.ToEntity<TValue>();
            ApplyVariantKey(qe);
            _marsDbContext.Entry(item).CurrentValues.SetValues(new
            {
                qe.Id,
                qe.Index,
                qe.Type,

                qe.Bool,
                qe.Int,
                qe.Float,
                qe.Decimal,
                qe.Long,
                qe.StringText,
                qe.StringShort,
                qe.DateTime,
                qe.VariantId,
                qe.VariantsIds,
                qe.ModelId,
            });
            item.ModifiedAt = modifiedAt;

        }

    }
}
