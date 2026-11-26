using Sergin.SharedKernel.Application.Securities.Authorization;
using Sergin.SharedKernel.Application.Securities.Users;
using Sergin.Administration.UserAccess.Application.Scopes;
using Sergin.Administration.UserAccess.Domain.Scopes;

namespace Sergin.Administration.UserAccess.Application.Authorization;

/// <summary>
/// SharedKernel's <see cref="IScopeDirectory"/>: every live scope an active assignment of the current user reaches,
/// whatever the assignment's permissions — unlike the tree query, which shows what <c>permission.ua.scopes.read</c>
/// reaches. A system identity reaches every scope. <see cref="GetGrantReachAsync"/> keeps each active grant where it
/// was given (one entry per grant: path and include-subtree, not expanded), from the same cached grants.
/// </summary>
internal sealed class ScopeDirectory(
    IScopeQueryRepository repository,
    IUserContext userContext,
    ScopedPermissionChecker checker) : IScopeDirectory
{
    public async Task<IReadOnlyList<ScopeOption>> GetReachableAsync(CancellationToken cancellationToken = default)
    {
        Func<ScopePath, bool> visible;

        if (userContext is ISystemUserContext)
        {
            visible = _ => true;
        }
        else
        {
            IReadOnlyCollection<EffectiveGrant> grants = await checker.GetActiveGrantsAsync(userContext.Id.Value, cancellationToken);

            if (grants.Count == 0)
            {
                return [];
            }

            visible = path => grants.Any(grant => grant.Covers(path));
        }

        IReadOnlyCollection<ScopeTreeRow> rows = await repository.GetTreeAsync(cancellationToken);

        return
        [
            .. ScopeTreeProjection.Project(rows, visible)
                .Select(scope => new ScopeOption(scope.Id, scope.ParentId, scope.Name, scope.Depth))
        ];
    }

    public async Task<ScopeReach> GetGrantReachAsync(CancellationToken cancellationToken = default)
    {
        if (userContext is ISystemUserContext)
        {
            return ScopeReach.Everything;
        }

        IReadOnlyCollection<EffectiveGrant> grants = await checker.GetActiveGrantsAsync(userContext.Id.Value, cancellationToken);

        return ScopeReach.Of(grants.Select(grant => new ScopeReachEntry(grant.ScopeId, grant.ScopePath.Value, grant.IncludeSubtree)));
    }
}
