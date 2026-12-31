// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Security;
using Windfang.Core.Security.Ldap;
using Windfang.Core.Security.Oidc;

namespace Windfang.Core.Demo;

/// <summary>
/// Zwei Anmeldedienste zum Ansehen. Sie sind abgeschaltet, weil es ihre Server nicht gibt: Sonst stünden auf
/// der Anmeldeseite der Demo Wege, die nirgends hinführen.
/// </summary>
public sealed class SignInDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 50;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var admin = await context.AsAsync(DemoAccounts.Administrator, Side.Management, ct);
        var roles = (await context.Get<Db>().ReadAsync(r => r.QueryAsync<Row>("SELECT id, built_in AS name FROM security_roles WHERE built_in IS NOT NULL"), ct)).ToDictionary(r => r.Name, r => r.Id);
        var providers = context.Get<ProviderService>();
        var texts = context.Texts;
        var domain = texts["plant.domain"];
        await providers.CreateAsync(admin, new ProviderInput
        {
            Id = "firma", Name = texts["provider"], Kind = ProviderKind.Ldap, Enabled = false, Position = 10, CreateUsers = true, Sides = new Optional<IReadOnlyList<Side>>([Side.Office], true), RoleIds = new Optional<IReadOnlyList<string>>([roles[BuiltInRoles.Sender]], true), Secret = "demo-kennwort",
            Ldap = new LdapSettings
            {
                Directory = LdapKind.ActiveDirectory, Servers = ["dc1." + domain, "dc2." + domain], Security = LdapSecurity.Ldaps, Bind = LdapBind.Service, ServiceUser = "svc-windfang@" + domain,
                BaseDn = "DC=" + domain.Replace(".", ",DC=", StringComparison.Ordinal), TimeoutSeconds = 10, SyncMinutes = 60,
            },
        }, ct);
        await providers.LinkAsync(admin, "firma", new GroupLink { ExternalId = "S-1-5-21-1004336348-1177238915-682003330-1127", Name = texts["provider.senders"], RoleIds = [roles[BuiltInRoles.Sender]] }, ct);
        await providers.LinkAsync(admin, "firma", new GroupLink { ExternalId = "S-1-5-21-1004336348-1177238915-682003330-1131", Name = texts["provider.approvers"], RoleIds = [roles[BuiltInRoles.Approver]] }, ct);
        await providers.CreateAsync(admin, new ProviderInput
        {
            Id = "entra", Name = "Microsoft 365", Kind = ProviderKind.Oidc, Enabled = false, Position = 20, CreateUsers = false, Sides = new Optional<IReadOnlyList<Side>>([Side.Office], true), Secret = "demo-geheimnis",
            Oidc = new OidcSettings
            {
                Service = OidcKind.EntraId, Issuer = "https://login.microsoftonline.com/11111111-2222-3333-4444-555555555555/v2.0", ClientId = "66666666-7777-8888-9999-aaaaaaaaaaaa", SubjectClaim = "oid",
            },
        }, ct);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
