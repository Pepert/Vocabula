namespace Vocabula.Api.Authorization;

public interface ICurrentAppUser
{
    Task<Guid> GetUserIdAsync();
}
