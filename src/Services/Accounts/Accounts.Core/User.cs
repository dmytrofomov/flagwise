namespace Accounts.Core;

public class User
{
    public Guid Id { get; set; }
    public required string UserName { get; set; }
    public bool IsBlocked { get; set; }
    public DateTime? BlockedAtUtc { get; set; }
}
