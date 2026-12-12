namespace BuildingBlocks.Messaging;

/// <summary>Local existence projection, populated only by Accounts' UserCreated event.</summary>
public class KnownUser
{
    public Guid UserId { get; set; }
}
