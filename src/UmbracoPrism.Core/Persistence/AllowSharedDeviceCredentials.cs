using Umbraco.Cms.Infrastructure.Migrations;

namespace UmbracoPrism.Core.Persistence;

/// <summary>
/// Makes a device credential unique per tenant, device and member. It was unique per tenant and
/// device, so a second member registering on a shared phone broke the constraint.
/// </summary>
public class AllowSharedDeviceCredentials(IMigrationContext context) : AsyncMigrationBase(context)
{
    internal const string IndexName = "IX_prismDeviceCredentials_TenantId_DeviceId_UserId";
    private const string OldIndexName = "IX_prismDeviceCredentials_TenantId_DeviceId";

    /// <inheritdoc />
    protected override Task MigrateAsync()
    {
        if (!IndexExists(IndexName))
        {
            Database.Execute($@"
                CREATE UNIQUE INDEX {IndexName}
                ON prismDeviceCredentials (TenantId, DeviceId, UserId);");
        }

        if (IndexExists(OldIndexName))
        {
            Delete.Index(OldIndexName).OnTable("prismDeviceCredentials").Do();
        }

        return Task.CompletedTask;
    }
}
