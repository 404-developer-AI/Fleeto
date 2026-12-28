using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Settings;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fleeto.Web.Tests;

/// <summary>
/// Backups made outside Fleeto (0.6.0): stored as no destination with a description, shown as healthy on the dashboard, and
/// Back up now explains that Fleeto makes none. Saving asks the workers to measure instance health again.
/// </summary>
[Collection(WebCollection.Name)]
public sealed class ExternalBackupTests
{
    private readonly WebFixture _fixture;

    public ExternalBackupTests(WebFixture fixture) => _fixture = fixture;

    private static BackupInput Input(string? external) =>
        new(BackupDestinationType.None, null, null, null, null, null, null, null, null, 2, external);

    [Fact]
    public async Task Backups_made_outside_Fleeto_are_kept_with_their_description_and_shown_as_handled()
    {
        var settings = _fixture.Services.GetRequiredService<SettingsService>();
        var dashboard = _fixture.Services.GetRequiredService<DashboardService>();
        var person = await _fixture.Database.CreateUserAsync(FleetoRoles.Admin);
        var admin = new Caller(person.Id, "Backup admin", person.Email!, [FleetoRoles.Admin], SystemClientScope.Instance, "127.0.0.1");
        try
        {
            var measured = _fixture.Database.Bus.PayloadsFor(NotificationChannels.InstanceHealth).Count;
            Assert.True((await settings.SaveBackupAsync(admin, Input("  Veeam, daily image of the VPS  "), await _fixture.NewCodeAsync(person.Id))).Success);
            // The workers measure instance health again at once instead of showing the old backup problem for 5 minutes.
            Assert.True(_fixture.Database.Bus.PayloadsFor(NotificationChannels.InstanceHealth).Count > measured);

            Assert.Equal("Veeam, daily image of the VPS", (await settings.GetBackupAsync(admin)).ExternalDescription);
            Assert.Equal("Veeam, daily image of the VPS", (await dashboard.GetBackupsAsync()).ExternalDescription);
            var now = await settings.RequestBackupNowAsync(admin);
            Assert.False(now.Success);
            Assert.Contains("outside Fleeto", now.Problem);

            Assert.False((await settings.SaveBackupAsync(admin, Input(new string('x', BackupSettings.MaxExternalDescriptionLength + 1)))).Success);
            Assert.False((await settings.SaveBackupAsync(WebFixtureBase.Technician(), Input("Veeam"))).Success);
        }
        finally
        {
            Assert.True((await settings.SaveBackupAsync(admin, Input(null), await _fixture.NewCodeAsync(person.Id))).Success);
        }

        Assert.Null((await settings.GetBackupAsync(admin)).ExternalDescription);
        Assert.Null((await dashboard.GetBackupsAsync()).ExternalDescription);
    }

    /// <summary>A backup holds the whole database, so who chooses its destination and key reads everything.</summary>
    [Fact]
    public async Task Only_an_admin_with_a_fresh_code_chooses_where_backups_go_and_the_key_that_opens_them()
    {
        var settings = _fixture.Services.GetRequiredService<SettingsService>();
        var person = await _fixture.Database.CreateUserAsync(FleetoRoles.Admin);
        var admin = new Caller(person.Id, "Backup admin", person.Email!, [FleetoRoles.Admin], SystemClientScope.Instance, "127.0.0.1");
        var operatorCaller = new Caller(Guid.NewGuid(), "Backup operator", "operator@example.com", ["Backup operator"], SystemClientScope.Instance,
            "127.0.0.1", Granted: new HashSet<string> { Permissions.BackupsManage });
        var first = NewKey();
        BackupInput To(string bucket, string publicKey, int hour = 2, string? secret = null) => new(BackupDestinationType.S3, "https://s3.example.com",
            "eu", bucket, null, "key-id", secret, null, publicKey, hour, null);
        try
        {
            Assert.Equal(SettingsService.BackupDestinationProblem, (await settings.SaveBackupAsync(operatorCaller, To("ours", first, secret: "s"))).Problem);
            Assert.False((await settings.SaveBackupAsync(admin, To("ours", first, secret: "s"))).Success);
            var saved = await settings.SaveBackupAsync(admin, To("ours", first, secret: "s"), await _fixture.NewCodeAsync(person.Id));
            Assert.True(saved.Success, saved.Problem);

            // The hour needs neither.
            Assert.True((await settings.SaveBackupAsync(operatorCaller, To("ours", first, hour: 4))).Success);
            Assert.True((await settings.SaveBackupAsync(admin, To("ours", first, hour: 5))).Success);

            foreach (var change in new[] { To("theirs", first), To("ours", NewKey()), To("ours", first, secret: "other"), Input(null), Input("Veeam") })
            {
                Assert.Equal(SettingsService.BackupDestinationProblem, (await settings.SaveBackupAsync(operatorCaller, change)).Problem);
                Assert.False((await settings.SaveBackupAsync(admin, change)).Success);
            }

            var now = await settings.GetBackupAsync(admin);
            Assert.Equal(("ours", first, 5), (now.S3Bucket, now.PublicKey, now.ScheduleHourUtc));
            var second = NewKey();
            Assert.True((await settings.SaveBackupAsync(admin, To("ours", second), await _fixture.NewCodeAsync(person.Id))).Success);
            await using var db = _fixture.Database.DbFactory.CreateSystem();
            Assert.Contains(await db.AuditEntries.AsNoTracking().Where(a => a.ActorId == person.Id.ToString()).Select(a => a.DetailsJson).ToListAsync(),
                d => d.Contains(SettingsService.BackupKeyId(first)!) && d.Contains(SettingsService.BackupKeyId(second)!));
        }
        finally
        {
            Assert.True((await settings.SaveBackupAsync(admin, Input(null), await _fixture.NewCodeAsync(person.Id))).Success);
        }
    }

    private static string NewKey() => BackupCipher.EncodePublicKey(BackupCipher.GenerateKeyPair().PublicKey);
}
