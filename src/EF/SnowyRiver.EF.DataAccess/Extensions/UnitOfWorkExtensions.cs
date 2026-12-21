using EntityFrameworkCore.UnitOfWork.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using SnowyRiver.EF.Extensions;

namespace SnowyRiver.EF.DataAccess.Extensions;

public static class UnitOfWorkExtensions
{
    extension(IUnitOfWork unitOfWork)
    {
        public async Task<TEntity> AddAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            ArgumentNullException.ThrowIfNull(entity);
            cancellationToken.ThrowIfCancellationRequested();

            var context = unitOfWork.DbContext;
            var navigations = GetDetachedNavigations(context, entity);
            var replacements = FindNavigationReplacements(context, navigations);
            var existing = await FindExistingNavigationsAsync(navigations, replacements, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (existing.Count > 1)
                replacements = FindNavigationReplacements(context, navigations, existing);

            var originallyTracked = GetTrackedEntries(context).Select(entry => entry.Entity)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            var undo = new Stack<Action>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ApplyNavigationReplacements(navigations, replacements, undo: undo))
                    navigations = GetDetachedNavigations(context, entity);

                foreach (var node in navigations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (existing.Contains(node.Entry.Entity))
                        node.Entry.State = EntityState.Unchanged;
                }

                var repository = unitOfWork.Repository<TEntity>();
                var added = await repository.AddAsync(entity, cancellationToken);

                // EF stops following navigations when it reaches an already tracked entity.
                foreach (var node in navigations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (node.Entry.State == EntityState.Detached)
                        await context.AddAsync(node.Entry.Entity, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return added;
            }
            catch
            {
                foreach (var entry in GetTrackedEntries(context))
                {
                    if (!originallyTracked.Contains(entry.Entity))
                        entry.State = EntityState.Detached;
                }
                while (undo.TryPop(out var restore)) restore();
                throw;
            }
        }

        public void AttachNavigationsIfNotDefaultKey<TEntity>(TEntity? entity)
            where TEntity : class
        {
            if (entity is null) return;

            var context = unitOfWork.DbContext;
            var navigations = GetDetachedNavigations(context, entity);
            var replacements = FindNavigationReplacements(context, navigations);
            if (ApplyNavigationReplacements(navigations, replacements, includeNewDependents: false))
                navigations = GetDetachedNavigations(context, entity);

            foreach (var node in navigations)
            {
                if (HasAssignedKey(node, OwnerIsTrackedAsExisting(node)))
                    node.Entry.State = EntityState.Unchanged;
            }
        }
    }

    private static EntityEntry[] GetTrackedEntries(DbContext context)
    {
        var detectChanges = context.ChangeTracker.AutoDetectChangesEnabled;
        try
        {
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            return context.ChangeTracker.Entries().ToArray();
        }
        finally
        {
            context.ChangeTracker.AutoDetectChangesEnabled = detectChanges;
        }
    }

    private static Dictionary<object, EntityEntry> FindNavigationReplacements(DbContext context,
        List<EntityEntryGraphNode> navigations, HashSet<object>? knownExisting = null)
    {
        var replacements = new Dictionary<object, EntityEntry>(ReferenceEqualityComparer.Instance);
        if (navigations.Count == 0) return replacements;

        var tracked = GetTrackedEntries(context)
            .Where(entry => entry.State != EntityState.Deleted && entry.Metadata.FindPrimaryKey() is not null)
            .GroupBy(entry => entry.Metadata.FindPrimaryKey()!)
            .ToDictionary(group => group.Key, group => group.ToList());
        foreach (var node in navigations)
        {
            var entry = node.Entry;
            var key = entry.Metadata.FindPrimaryKey();
            if (key is null || replacements.ContainsKey(entry.Entity))
                continue;

            var ownership = GetInboundOwnership(node);
            var originalOwner = node.SourceEntry!;
            var owner = replacements.GetValueOrDefault(originalOwner.Entity) ?? originalOwner;
            if (!HasAssignedKey(node, owner.State is EntityState.Unchanged or EntityState.Modified ||
                knownExisting?.Contains(owner.Entity) == true))
                continue;

            var candidates = tracked.GetValueOrDefault(key);
            var match = candidates?.FirstOrDefault(candidate => !ReferenceEquals(candidate.Entity, entry.Entity) &&
                entry.Metadata.ClrType.IsInstanceOfType(candidate.Entity) &&
                key.Properties.All(property => property.GetKeyValueComparer().Equals(
                    GetNavigationKeyValue(entry, property, ownership, owner), candidate.Property(property).CurrentValue)));
            if (match is not null)
                replacements.Add(entry.Entity, match);
            else if (knownExisting?.Contains(entry.Entity) == true)
            {
                if (candidates is null)
                    tracked.Add(key, [entry]);
                else if (!candidates.Any(candidate => ReferenceEquals(candidate.Entity, entry.Entity)))
                    candidates.Add(entry);
            }
        }

        return replacements;
    }

    private static bool ApplyNavigationReplacements(List<EntityEntryGraphNode> navigations,
        Dictionary<object, EntityEntry> replacements, bool includeNewDependents = true, Stack<Action>? undo = null)
    {
        if (replacements.Count == 0) return false;

        foreach (var node in navigations)
        {
            var source = node.SourceEntry!;
            var navigation = node.InboundNavigation!;
            var incoming = node.Entry.Entity;
            var target = replacements.GetValueOrDefault(incoming);
            if (replacements.TryGetValue(source.Entity, out var canonicalSource))
            {
                if (!includeNewDependents || target is not null) continue;

                // Keep dependents that arrived through a duplicate principal without applying its scalar values.
                if (navigation is INavigation { IsOnDependent: false } dependent)
                {
                    if (dependent.GetCollectionAccessor() is { } collection)
                    {
                        if (undo is not null && !collection.Contains(canonicalSource.Entity, incoming))
                            undo.Push(() => collection.Remove(canonicalSource.Entity, incoming));
                        collection.Add(canonicalSource.Entity, incoming, forMaterialization: false);
                    }
                    else
                    {
                        var reference = canonicalSource.Reference(dependent.Name);
                        if (reference.CurrentValue is null)
                        {
                            undo?.Push(() => reference.CurrentValue = null);
                            reference.CurrentValue = incoming;
                        }
                    }
                }
            }
            else if (target is not null)
            {
                if (navigation.GetCollectionAccessor() is { } collection)
                {
                    if (undo is not null)
                    {
                        var hadIncoming = collection.Contains(source.Entity, incoming);
                        var hadTarget = collection.Contains(source.Entity, target.Entity);
                        // A collection can reject the replacement after the original element was removed.
                        undo.Push(() =>
                        {
                            if (!hadTarget) collection.Remove(source.Entity, target.Entity);
                            if (hadIncoming) collection.Add(source.Entity, incoming, forMaterialization: false);
                        });
                    }
                    collection.Remove(source.Entity, incoming);
                    collection.Add(source.Entity, target.Entity, forMaterialization: false);
                }
                else
                {
                    var reference = source.Reference(navigation.Name);
                    undo?.Push(() => reference.CurrentValue = incoming);
                    reference.CurrentValue = target.Entity;
                }
            }
        }

        return true;
    }

    private static object? GetNavigationKeyValue(EntityEntry entry, IProperty property, IForeignKey? ownership, EntityEntry owner)
    {
        if (ownership is not null)
        {
            for (var i = 0; i < ownership.Properties.Count; i++)
            {
                if (ownership.Properties[i] == property)
                    return owner.Property(ownership.PrincipalKey.Properties[i]).CurrentValue;
            }
        }

        return entry.Property(property).CurrentValue;
    }

    private static List<EntityEntryGraphNode> GetDetachedNavigations(DbContext context, object entity)
    {
        var navigations = new List<EntityEntryGraphNode>();
        if (context.Model.FindRuntimeEntityType(entity.GetType())?.FindPrimaryKey() is null) return navigations;

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        context.ChangeTracker.TrackGraph(entity, (Root: entity, Visited: visited, Navigations: navigations), static node =>
        {
            if (node.SourceEntry is not null && node.Entry.State == EntityState.Detached &&
                !ReferenceEquals(node.Entry.Entity, node.NodeState.Root))
                node.NodeState.Navigations.Add(node);

            return node.NodeState.Visited.Add(node.Entry.Entity);
        });
        return navigations;
    }

    private static async Task<HashSet<object>> FindExistingNavigationsAsync(
        List<EntityEntryGraphNode> navigations, Dictionary<object, EntityEntry> replacements, CancellationToken cancellationToken)
    {
        var existing = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var originalOwnerKeys = new List<(PropertyEntry Property, object? Value)>();
        try
        {
            foreach (var node in navigations.DistinctBy(node => node.Entry.Entity, ReferenceEqualityComparer.Instance))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = node.Entry;
                if (replacements.ContainsKey(entry.Entity)) continue;
                var originalSource = node.SourceEntry!;
                var source = replacements.GetValueOrDefault(originalSource.Entity) ?? originalSource;
                var ownerExists = source.State is EntityState.Unchanged or EntityState.Modified || existing.Contains(source.Entity);
                if (!HasAssignedKey(node, ownerExists)) continue;

                // Temporarily supply the owner's foreign key values, including shadow keys.
                if (GetInboundOwnership(node) is { } ownership)
                {
                    for (var i = 0; i < ownership.Properties.Count; i++)
                    {
                        var property = entry.Property(ownership.Properties[i]);
                        var ownerValue = source.Property(ownership.PrincipalKey.Properties[i]).CurrentValue;
                        if (Equals(property.CurrentValue, ownerValue)) continue;
                        originalOwnerKeys.Add((property, property.CurrentValue));
                        property.CurrentValue = ownerValue;
                    }
                }

                if (await entry.GetDatabaseValuesAsync(cancellationToken) is not null)
                    existing.Add(entry.Entity);
            }
        }
        finally
        {
            foreach (var (property, value) in originalOwnerKeys)
                property.CurrentValue = value;
        }

        return existing;
    }

    private static bool OwnerIsTrackedAsExisting(EntityEntryGraphNode node)
        => node.SourceEntry?.State is EntityState.Unchanged or EntityState.Modified;

    private static IForeignKey? GetInboundOwnership(EntityEntryGraphNode node)
        => node.Entry.Metadata.FindOwnership() is { } ownership && node.InboundNavigation == ownership.PrincipalToDependent
            ? ownership : null;

    private static bool HasAssignedKey(EntityEntryGraphNode node, bool ownerExists)
    {
        var entry = node.Entry;
        if (entry.Metadata.FindPrimaryKey() is not { } key) return false;

        if (GetInboundOwnership(node) is { } ownership)
        {
            // The owner supplies its key values during relationship fixup.
            return ownerExists &&
                key.Properties.Where(property => !ownership.Properties.Contains(property))
                    .All(property => HasAssignedOwnedKeyValue(entry, property));
        }

        return entry.IsKeySet && !entry.IsDefaultKeyValue(key);
    }

    private static bool HasAssignedOwnedKeyValue(EntityEntry entry, IProperty property)
    {
        if (property.ValueGenerated != ValueGenerated.OnAdd) return true;

        var value = entry.Property(property);
        return !value.IsTemporary && !Equals(value.CurrentValue, property.Sentinel);
    }
}
