using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SnowyRiver.Domain.Shared.Entities;
using EntityFramework = Microsoft.EntityFrameworkCore.EF;

namespace SnowyRiver.EF.Extensions;
public static class EfCoreExtensions
{
    private const string SoftDeletionFilterName = "SnowyRiver.SoftDeletion";

    /// <summary>Adds a soft-deletion filter alongside the model's existing filters.</summary>
    public static void EnableSoftDeletionGlobalFilter(this ModelBuilder modelBuilder)
    {
        var hierarchies = modelBuilder.Model.GetEntityTypes()
            .Where(entityType => SupportsSoftDeletion(entityType) && !SupportsSoftDeletion(entityType.BaseType))
            .GroupBy(entityType => entityType.GetRootType());

        foreach (var hierarchy in hierarchies)
        {
            var root = hierarchy.Key;
            var existing = root.GetDeclaredQueryFilters().FirstOrDefault(filter => filter.IsAnonymous)?.Expression;
            var parameter = existing?.Parameters[0] ?? Expression.Parameter(root.ClrType, "entity");
            var predicate = hierarchy.Select(entityType => CreatePredicate(parameter, entityType.ClrType))
                .Aggregate(Expression.AndAlso);

            if (existing is null)
                root.SetQueryFilter(SoftDeletionFilterName, Expression.Lambda(predicate, parameter));
            else
                root.SetQueryFilter(Expression.Lambda(Expression.AndAlso(existing.Body, predicate), parameter));
        }
    }

    private static bool SupportsSoftDeletion(IMutableEntityType? entityType)
        => entityType is not null && !entityType.IsOwned() &&
           typeof(ISoftDelete).IsAssignableFrom(entityType.ClrType) &&
           entityType.FindProperty(nameof(ISoftDelete.IsDeleted))?.ClrType == typeof(bool);

    private static Expression CreatePredicate(ParameterExpression root, Type entityType)
    {
        var entity = root.Type == entityType ? (Expression)root : Expression.Convert(root, entityType);
        var isDeleted = Expression.Call(typeof(EntityFramework), nameof(EntityFramework.Property), [typeof(bool)],
            entity, Expression.Constant(nameof(ISoftDelete.IsDeleted)));
        var active = Expression.Not(isDeleted);
        // A subtype can opt into soft deletion without filtering its siblings.
        return root.Type == entityType
            ? active
            : Expression.OrElse(Expression.Not(Expression.TypeIs(root, entityType)), active);
    }
}
