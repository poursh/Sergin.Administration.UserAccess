# UserAccess module

Schema `ua`, routes `/ua/`, texts `user-access.*`, permissions `permission.ua.*`.
Users, scopes and roles: **scoped RBAC**. Roles belong to a node of a scope tree and are assigned to users per scope.
It is also the authorization half of Keycloak sign-in. Keycloak grants nothing; every permission comes from `ua`.

## Embed-only

No solution file and no props files (see `README.md`). Builds only as a submodule in a host that also has SharedKernel (today Sergin.MeterMinder).

- Build and test through the host's solution.
- Generic rules (layering, CQRS, naming, validation, Blazor): the host's `.claude/CLAUDE.md` and `docs/architecture/`. This module is their reference implementation, so `Users/` is the shape to copy.
- Use this repo's `/add-feature` skill for a new slice here.

## Aggregates

| Root | Features | Notes |
|---|---|---|
| `User` | none (permissions only) | Child `RoleAssignment` |
| `Role` | `Audited().SoftDeletable().Versioned()` | Owned `role_permissions` |
| `Scope` | `Audited().SoftDeletable().Versioned()` | Tree with `ltree` path |

None is `Scoped()`. A user's permission is checked against the scope the command names, in the handler (below).

### Scope

- One tree. `Path` is the chain of `ScopeId.Label`s (32 hex, no hyphens), stored as `ltree` with a GiST index.
- "S is below T": `t.path @> s.path` in SQL, `ScopePath.IsAncestorOrSelfOf` in C#.
- The root has the fixed id `Scope.RootId` (`...00b1`) and is seeded by the migration. Nothing creates another root.
- `MoveUnder(newParent, subtree, movedAtUtc)` re-paths the subtree in memory and raises `ScopesMovedDomainEvent`. `ScopesMovedTranslator` publishes `sk.scopes.moved.v1`, so other modules rewrite their `scope_path`.
- `MoveScopeCommandValidator` refuses a move that would strand an assignment (BR-6).

### Role

- Owned by a scope (`OwnerScopeId`). Optionally **inheritable**.
- Assignable at its owner, or below it when inheritable (`Role.IsAssignableAt`, BR-2/BR-3). A root-owned inheritable role is global (BR-7).
- `RoleName` is unique per owner scope (index) and along the ancestor line (validator only, BR-4).
- A role holds `Permission` from `SharedKernel.Domain` directly. Do not add a module-local permission string type.
- `role_permissions` is `OwnsMany` onto `Permission`. No value converter.
- Adding a permission is capped by what the actor holds at the owner scope (BR-1, `PermissionCeiling`).
- Create and Grant validators refuse a permission no `PermissionDefinition` covers. Revoke does not check, so a stale grant can always be removed.
- `Role.DefaultRoleName` (`viewer`, root-owned) is assigned to every newly provisioned user.

### User

- `Create(UserName)` for a local user. `CreateFromExternalIdentity(...)` for a Keycloak user.
- `ExternalId` is the provider's `sub`: unique, nullable (older rows have none).
- `UserName` is an alternate key: `IUniqueKeyRepository<UserName>`, unique index `ix_users_user_name`. `ExternalId` is unique too but not declared as a key: no command takes it from a caller.
- `Deactivate()`. There is no Activate.
- `RoleAssignment` (`Domain/Users/Assignments/`): `RoleId`, `ScopeId`, `IncludeSubtree`, optional validity window, revocation stamps. Created by `User.AssignRole` (checks BR-2). Revoke stamps the row and keeps it.
- `role_assignments` is a regular child entity (it has an id and is revoked by id), not owned.

## Permission checks

Two kinds. Choosing the right one is the main decision for a slice.

- **Scoped** (scopes, roles, assignments): the configuration requires `<Aggregate>Permissions.Manage` (or `Read`), which passes on any scope. **The handler then checks the target scope**: `IScopeAuthorization.CurrentUserHasAsync(permission, targetScopeId)`, else `Error.Forbidden()`.
  - Target: the parent for a create, the owner scope for a role, the assignment's scope for assign and revoke, **both ends** for a move.
- **Global** (user CRUD and user-level reads): `RequirePermissions(UserPermissions.X)` only.
  - `DeactivateUser`, `GetUserAssignments` and `GetUserEffectivePermissions` also ask `UserReachGuard`: every live assignment of the target user must be inside the caller's reach. A regional administrator cannot deactivate or inspect the root administrator.

### How a check is answered

- Sign-in stamps only `sergin:user_id`. `IUserContext` has no permissions.
- `ScopedPermissionChecker` reads a user's live grants with one Dapper query (`EffectiveGrantQueryRepository`), cached in `EffectiveGrantCache`, and answers in memory.
- `permission.sys.platform-all` grants everything its role reaches.
- An unknown or deleted target, or an inactive user, grants nothing.
- `IScopeAuthorization` **denies on any exception** (NFR-5).
- **Cache invalidation is the handler's job**: every write that changes a scope, role, assignment or `IsActive` calls `IAuthorizationCacheInvalidator.Invalidate()` **after** `SaveChangesAsync`. In-process only.

### Services other modules use

| SharedKernel contract | Implementation | Used for |
|---|---|---|
| `IExternalIdentityResolver` | `ExternalIdentityResolver` | OIDC callback: find or create the user |
| `IScopedPermissionChecker`, `IScopePathResolver` | `ScopedPermissionChecker` | every check; scope paths |
| `IScopeDirectory` | `ScopeDirectory` | scope picker; grant reach for Notifications |
| `IUserDirectory` | `UserDirectory` | "by …" names in the info dialog |
| `IDevUserSeeder` | `DevUserSeeder` | DevUser mode: the dev user gets `administrator` at the root |

## Things that are easy to break

- **`ProvisionExternalUserCommand` must never require a permission.** It runs in the OIDC callback while the user is still anonymous. A permission there fails every login.
- **`ProvisionExternalUserCommandValidator` must never check `UserName` uniqueness.** On every returning sign-in the name is taken by the row about to be found. The validator is lenient on purpose: it refuses only what the database would refuse.
- **Foreign keys to soft-deletable rows use `DeleteBehavior.ClientNoAction`**, never `Restrict`. `Restrict` made a cascading role delete try to write `role_id = NULL`.
- **`MoveScope` and `DeleteScope` take no expected version** (`WithoutExpectedVersion()`). A move re-paths several versioned scopes and a cascading delete removes roles; one expected version can guard only one root per save.
- **`User` has no text category.** Its permission labels sit on the fallback key `user-access.users.permissions.*`. Giving `User` a `Texts(...)` would move them and orphan translations. For `Role` and `Scope`, `Texts(...)` and `Permissions(...)` are declared together.
- **The user list reads paging only.** `Term`, `Filtering` and `Sorting` are dropped by `UserQueryRepository` (hardcoded `ORDER BY id`). Do not add a search box or sort labels until the repository reads them.

## Database

- `UserAccessDbContext`, schema `ua`. Implements `IOutboxDbContext`.
- One migration, `InitialCreate`. It also seeds, with fixed ids: the Root scope, `administrator` (holds `permission.sys.platform-all`) and `viewer` (holds only `permission.ua.users.read`).
  - The migration names no other module's permission. A host grants `viewer` its other reads itself.
  - Seed rows: one `InsertData` per row (CA1814 refuses `object[,]`); role permissions through `migrationBuilder.Sql` for `now()`.

## Pages

All generated. Thin pages with `@page`, a `@layout` and one generated view.

- **Users** (`UserViewConfiguration`): Deactivate asks first and shows only while active. Assignments are `Section<UserAssignmentsSection>()`.
- **Scopes** (`ScopeViewConfiguration`): `Tree<ScopeTreeItem>` inside `ScopeTreeLayout`. Inline rename. Move and Delete only for a scope with a parent. "New child scope" action. `ScopeRolesSlot` lists roles.
- **Roles** (`RoleViewConfiguration`): `BelongsTo` the owner scope. Pages live under the scope tree: `/ua/scopes/{scopeId}/roles/new` and `/ua/scopes/{scopeId}/roles/{id}` (`DetailUnderParent`). Every link to a role names its owner scope. Inline rename and inheritability. Delete has a Cascade checkbox. `RolePermissionsSlot` holds the permission picker.
- Nav: Users (`/ua/users`, Order 200) and Scopes (`/ua/scopes`, Order 210) in the Administration group under the caption "User Access". Roles have no nav entry.
- No `ua` aggregate has an audit query, so there is no info button.

## Texts

- `.Application.Configurations`: `UserTexts`, `AssignmentTexts` (child of `UserTexts`), `RoleTexts`, `ScopeTexts`.
- RCL: `UserUiTexts`, `AssignmentUiTexts`, `RoleUiTexts`, `ScopeUiTexts`, `UserAccessUiTexts.MenuTitle`.
- Domain error keys: `ScopeErrorKeys`, `UserErrorKeys`, `RoleAssignmentErrorKeys` in `.Domain`.
- The role permission picker groups permissions by nav group, then by aggregate (`PermissionLabels.Sections`).
- Unconfigured on purpose (outside the field-text guard): `ProvisionExternalUserCommand`, `GetScopeTree`, `GetScopeById`, `GetRoleById`, `GetAssignableRoles`.

## Design

Host repo: `docs/superpowers/specs/2026-10-09-scoped-rbac-design.md`. Comment ids (FR-n, BR-n, NFR-n, AC-n) refer to the "Scoped RBAC Authorization: Requirements" document.
