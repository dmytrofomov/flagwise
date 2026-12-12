namespace Accounts.Core;

public interface IRegistrationStore
{
    Task<bool> TryRegisterAsync(User user, CancellationToken ct);
}

public enum RegistrationStatus { Created, InvalidName, NameTaken }
public sealed record RegistrationResult(RegistrationStatus Status, User? User = null);

public sealed class RegisterUser(IRegistrationStore store)
{
    public async Task<RegistrationResult> ExecuteAsync(string? name, CancellationToken ct)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
            return new(RegistrationStatus.InvalidName);

        var user = new User { Id = Guid.NewGuid(), UserName = name };
        return await store.TryRegisterAsync(user, ct)
            ? new(RegistrationStatus.Created, user)
            : new(RegistrationStatus.NameTaken);
    }
}
