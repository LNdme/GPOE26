using Microsoft.EntityFrameworkCore;
using User.Model;
using User.Service;

namespace User.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class WorkspaceProvisioningTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Any_account_can_create_one_family_workspace_with_local_guardian_rights()
    {
        await using var db = fixture.NewContext();
        var user = PostgresFixture.NewUser("family-member", UserRole.Student);
        db.AppUsers.Add(user);
        await db.SaveChangesAsync(Ct);

        var workspaces = new WorkspaceService(db);
        await workspaces.EnsureFamilyWorkspaceAsync(user.Id, cancellationToken: Ct);
        await workspaces.EnsureFamilyWorkspaceAsync(user.Id, cancellationToken: Ct);

        var mine = await workspaces.GetMineAsync(user.Id, Ct);
        var family = Assert.Single(mine, workspace => workspace.Kind == WorkspaceKind.Family);
        Assert.Contains(WorkspaceRole.Owner, family.Roles);
        Assert.Contains(WorkspaceRole.Guardian, family.Roles);
        Assert.Equal(2, mine.Count);
    }

    [Fact]
    public async Task Organization_owner_access_is_added_to_the_workspace_without_a_purchase()
    {
        await using var db = fixture.NewContext();
        var user = PostgresFixture.NewUser("org-owner", UserRole.Student);
        var organization = new Organization { Name = "Collectif de test", Type = OrganizationType.Institution };
        db.AppUsers.Add(user);
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);

        var spaces = new SpaceService(db, PostgresFixture.Config());
        await spaces.GrantRoleAsync(organization.Id, user.Id, OrganizationRole.Owner);
        await db.SaveChangesAsync(Ct);

        var workspaces = new WorkspaceService(db);
        var workspace = await workspaces.EnsureOrganizationWorkspaceAsync(organization.Id, Ct);
        await workspaces.EnsureMembershipForRoleAsync(workspace, user.Id, WorkspaceRole.Admin, Ct);

        var membership = await workspaces.GetMembershipAsync(workspace.Id, user.Id, Ct);
        Assert.NotNull(membership);
        Assert.Contains(WorkspaceRole.Admin, membership.Roles);
        Assert.Equal(0, await db.Subscriptions.CountAsync(subscription => subscription.OrganizationId == organization.Id, Ct));
    }
}
