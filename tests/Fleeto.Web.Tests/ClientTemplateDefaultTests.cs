using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// The default client template (0.9.0): at most one per instance, taken from the previous one when another becomes the default,
/// shown in the list, audited, and refused without the permission to edit client templates.
/// </summary>
[Collection(WebCollection.Name)]
public class ClientTemplateDefaultTests
{
    private readonly WebFixture _fixture;

    public ClientTemplateDefaultTests(WebFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<Guid> CreateTemplateAsync(Caller caller)
    {
        var templates = _fixture.Services.GetRequiredService<ClientTemplateService>();
        var created = await templates.SaveAsync(caller, null, new ClientTemplateInput("Default " + Guid.NewGuid().ToString("N")[..8], null,
            [new ClientTemplateSiteInput(null, "Main site", null, null, [])]));
        Assert.True(created.Success, created.Problem);
        return created.Value;
    }

    [Fact]
    public async Task One_template_at_most_is_the_default_and_every_change_is_audited()
    {
        var caller = WebFixtureBase.Technician();
        var templates = _fixture.Services.GetRequiredService<ClientTemplateService>();
        var first = await CreateTemplateAsync(caller);
        var second = await CreateTemplateAsync(caller);

        var made = await templates.SetDefaultAsync(caller, first, true);
        Assert.True(made.Success, made.Problem);
        var list = await templates.ListAsync(caller);
        Assert.Equal(first, Assert.Single(list, t => t.IsDefault).Id);

        // Making another the default takes it from the first.
        var moved = await templates.SetDefaultAsync(caller, second, true);
        Assert.True(moved.Success, moved.Problem);
        list = await templates.ListAsync(caller);
        Assert.Equal(second, Assert.Single(list, t => t.IsDefault).Id);

        // Asking again changes nothing and is not audited twice.
        Assert.True((await templates.SetDefaultAsync(caller, second, true)).Success);

        var cleared = await templates.SetDefaultAsync(caller, second, false);
        Assert.True(cleared.Success, cleared.Problem);
        Assert.DoesNotContain(await templates.ListAsync(caller), t => t.IsDefault);

        await using var check = _fixture.Database.DbFactory.CreateSystem();
        Assert.Equal(1, await check.AuditEntries.CountAsync(a => a.Action == AuditActions.ClientTemplateDefaultChanged && a.TargetId == first.ToString()));
        Assert.Equal(2, await check.AuditEntries.CountAsync(a => a.Action == AuditActions.ClientTemplateDefaultChanged && a.TargetId == second.ToString()));
    }

    [Fact]
    public async Task The_database_refuses_a_second_default()
    {
        var caller = WebFixtureBase.Technician();
        var templates = _fixture.Services.GetRequiredService<ClientTemplateService>();
        var first = await CreateTemplateAsync(caller);
        var second = await CreateTemplateAsync(caller);
        Assert.True((await templates.SetDefaultAsync(caller, first, true)).Success);

        await using var db = _fixture.Database.DbFactory.CreateSystem();
        var template = await db.ClientTemplates.SingleAsync(t => t.Id == second);
        template.IsDefault = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.True((await templates.SetDefaultAsync(caller, first, false)).Success);
    }

    [Fact]
    public async Task A_copy_is_not_the_default_and_deleting_the_default_leaves_none()
    {
        var caller = WebFixtureBase.Technician();
        var templates = _fixture.Services.GetRequiredService<ClientTemplateService>();
        var template = await CreateTemplateAsync(caller);
        Assert.True((await templates.SetDefaultAsync(caller, template, true)).Success);

        var copy = await templates.CopyAsync(caller, template, "Copy " + Guid.NewGuid().ToString("N")[..8]);
        Assert.True(copy.Success, copy.Problem);
        Assert.Equal(template, Assert.Single(await templates.ListAsync(caller), t => t.IsDefault).Id);

        Assert.True((await templates.DeleteAsync(caller, template)).Success);
        Assert.DoesNotContain(await templates.ListAsync(caller), t => t.IsDefault);
    }

    [Fact]
    public async Task Read_only_users_cannot_change_the_default()
    {
        var template = await CreateTemplateAsync(WebFixtureBase.Technician());
        var readOnly = WebFixtureBase.CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.ReadOnly);
        var templates = _fixture.Services.GetRequiredService<ClientTemplateService>();

        var result = await templates.SetDefaultAsync(readOnly, template, true);
        Assert.Equal(ServiceResult.ForbiddenProblem, result.Problem);
        Assert.DoesNotContain(await templates.ListAsync(WebFixtureBase.Technician()), t => t.Id == template && t.IsDefault);
    }
}
