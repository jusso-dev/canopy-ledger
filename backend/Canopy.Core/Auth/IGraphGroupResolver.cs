namespace Canopy.Core.Auth;

public interface IGraphTokenProvider
{
    Task<string> GetTokenAsync(CancellationToken ct = default);
}

public interface IGraphGroupResolver
{
    Task<IReadOnlySet<string>> CheckMemberGroupsAsync(
        string userObjectId,
        IReadOnlyCollection<string> groupIds,
        CancellationToken ct = default);
}
