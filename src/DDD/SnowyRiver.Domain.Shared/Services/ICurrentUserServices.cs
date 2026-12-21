namespace SnowyRiver.Domain.Shared.Services;

public interface ICurrentUserServices
{
    public Guid? TeamId { get; }
    public Guid? UserId { get; }

    (Guid? UserId, Guid? TeamId) GetCurrentActor() => (UserId, TeamId);
}
