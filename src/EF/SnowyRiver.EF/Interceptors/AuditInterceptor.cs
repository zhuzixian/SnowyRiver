using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SnowyRiver.Domain.Shared.Entities;
using SnowyRiver.Domain.Shared.Services;

namespace SnowyRiver.EF.Interceptors;

public class AuditInterceptor(ICurrentUserServices currentUserServices): SaveChangesInterceptor
{
    private readonly AsyncLocal<AuditSnapshot?> _snapshot = new();

    protected ICurrentUserServices CurrentUserServices => currentUserServices;

    protected AuditSnapshot CurrentAudit => _snapshot.Value ?? new AuditSnapshot(CurrentUserServices);

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (eventData.Context is not null)
        {
            AuditSave(eventData.Context);
        }

        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
        {
            AuditSave(eventData.Context);
        }

        return new ValueTask<InterceptionResult<int>>(result);
    }

    private void AuditSave(DbContext context)
    {
        var previous = _snapshot.Value;
        _snapshot.Value = new AuditSnapshot(CurrentUserServices);
        try
        {
            UpdateAuditFields(context);
        }
        finally
        {
            _snapshot.Value = previous;
        }
    }

    protected virtual void UpdateAuditFields(DbContext context)
    {
        var tracker = context.ChangeTracker;
        var autoDetectChanges = tracker.AutoDetectChangesEnabled;
        if (autoDetectChanges)
        {
            tracker.DetectChanges();
        }

        var entries = tracker.GetEntriesForState(added: true, modified: true, deleted: false, unchanged: false).ToArray();
        var audit = CurrentAudit;

        foreach (var entry in entries)
        {
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity is IHasCreationTime creation)
                {
                    creation.CreationTime = audit.Timestamp;
                }
                if (entry.Entity is IHasUserId user)
                {
                    user.UserId = audit.Actor.UserId;
                }
                if (entry.Entity is IHasTeamId team)
                {
                    team.TeamId = audit.Actor.TeamId;
                }
                if (entry.Entity is ICreationAudited creator)
                {
                    (creator.CreatorUserId, creator.CreatorTeamId) = audit.Actor;
                }

                continue;
            }

            if (entry.State != EntityState.Modified) continue;

            if (entry.Entity is IHasModificationTime modification)
            {
                modification.LastModificationTime = audit.Timestamp;
                TrackAuditChange(entry, nameof(IHasModificationTime.LastModificationTime), autoDetectChanges);
            }
            if (entry.Entity is IModificationAudited modifier)
            {
                (modifier.LastModifierUserId, modifier.LastModifierTeamId) = audit.Actor;
                TrackAuditChange(entry, nameof(IModificationAudited.LastModifierUserId), autoDetectChanges);
                TrackAuditChange(entry, nameof(IModificationAudited.LastModifierTeamId), autoDetectChanges);
            }
        }
    }

    private static void TrackAuditChange(EntityEntry entry, string propertyName, bool autoDetectChanges)
    {
        if (autoDetectChanges || entry.Metadata.FindProperty(propertyName) is not { } metadata) return;

        var property = entry.Property(metadata);
        if (!Equals(property.CurrentValue, property.OriginalValue))
        {
            property.IsModified = true;
        }
    }

    protected sealed class AuditSnapshot(ICurrentUserServices users)
    {
        private (Guid? UserId, Guid? TeamId)? _actor;

        public DateTime Timestamp { get; } = DateTime.Now;

        public (Guid? UserId, Guid? TeamId) Actor => _actor ??= users.GetCurrentActor();
    }
}
