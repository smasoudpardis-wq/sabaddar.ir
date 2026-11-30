using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.Workers;

// RetailCloud.Workers (D04 §4): outbox relay, process managers and outbound adapters. Connects as a member of
// rc_worker (NOBYPASSRLS): every unit of work carries a tenant context (TM-042).
HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
string connectionString = builder.Configuration.GetConnectionString("Main")
                          ?? throw new InvalidOperationException("ConnectionStrings:Main is required.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<IUnitOfWork, PostgresUnitOfWork>();
builder.Services.AddRetailCloudTelemetry(builder.Configuration, "retailcloud-workers");   // US-008: traces over OTLP
builder.Services.AddSingleton<RetailCloud.BuildingBlocks.Application.PrometheusRegistry>();
builder.Services.AddHostedService<MetricsServer>();   // US-008: /metrics on Observability:MetricsPort
builder.Services.AddSingleton<IOutbox, PostgresOutbox>(_ => new PostgresOutbox());
builder.Services.AddSingleton(new OutboxRelayOptions());
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddSingleton<MessagingRetention>();
builder.Services.AddSingleton<AuditChainVerifier>();
builder.Services.AddSingleton<IAuditLog, PostgresAuditLog>();
ObjectStorageOptions? storage = builder.Configuration.GetSection("Storage").Get<ObjectStorageOptions>();
builder.Services.AddSingleton<IObjectStorage>(storage is { ServiceUrl.Length: > 0 } ? new S3ObjectStorage(storage) : new UnconfiguredObjectStorage());
builder.Services.AddSingleton<IIntegrationEventConsumer, RetailCloud.Platform.Infrastructure.DataExportConsumer>();   // TEN-005
builder.Services.AddSingleton<RetailCloud.Platform.Infrastructure.ExportRetention>();
builder.Services.AddSingleton<RetailCloud.Platform.Infrastructure.RetentionJob>();
builder.Services.AddSingleton<RetailCloud.Receivables.Application.ICreditPolicies, RetailCloud.Receivables.Infrastructure.PostgresCreditPolicies>();   // US-125
builder.Services.AddSingleton<RetailCloud.Receivables.Application.ICreditUpkeep, RetailCloud.Receivables.Infrastructure.PostgresCreditUpkeep>();
builder.Services.AddSingleton<RetailCloud.Notifications.Application.INotifications, RetailCloud.Notifications.Infrastructure.PostgresNotifications>();
builder.Services.AddSingleton<RetailCloud.Receivables.Application.ICreditLedger, RetailCloud.Receivables.Infrastructure.PostgresCreditLedger>();   // US-147: owed before erasing
builder.Services.AddSingleton<RetailCloud.CustomerIdentity.Application.IMemberships, RetailCloud.CustomerIdentity.Infrastructure.PostgresMemberships>();
builder.Services.AddSingleton<RetailCloud.CustomerIdentity.Application.ICustomerErasures, RetailCloud.CustomerIdentity.Infrastructure.PostgresCustomerErasures>();
builder.Services.AddSingleton<RetailCloud.Workers.ErasureJob>();
builder.Services.AddSingleton<RetailCloud.Workers.CreditJob>();   // BR-087, TEN-005.1
// Consumers (IIntegrationEventConsumer), one per module and purpose. Never rename a deployed consumer (inbox key).
builder.Services.AddSingleton<IIntegrationEventConsumer, RetailCloud.IdentityAccess.Infrastructure.OwnerMembershipConsumer>();
builder.Services.AddSingleton<IIntegrationEventConsumer, RetailCloud.Inventory.Infrastructure.DefaultWarehouseConsumer>();
builder.Services.AddSingleton<IIntegrationEventConsumer, RetailCloud.Accounting.Infrastructure.TenantAccountingSetupConsumer>();
builder.Services.AddSingleton<RetailCloud.Accounting.Application.IJournals, RetailCloud.Accounting.Infrastructure.PostgresJournals>();
builder.Services.AddSingleton<IIntegrationEventConsumer, RetailCloud.Accounting.Infrastructure.ShiftCashVarianceConsumer>();   // ACC-004, UC-06
// US-144 / DI-065: the customer's verified contact and consent are read by the Workers only when a message is about to go out.
if (builder.Configuration["CustomerIdentity:EncryptionKey"] is { Length: >= 44 } encKey && builder.Configuration["CustomerIdentity:IndexKey"] is { Length: >= 44 } idxKey)
{
    builder.Services.AddSingleton<RetailCloud.CustomerIdentity.Application.IContactProtector>(RetailCloud.CustomerIdentity.Infrastructure.AesContactProtector.FromBase64(encKey, idxKey));
    builder.Services.AddSingleton<RetailCloud.CustomerIdentity.Application.ICustomerLinks, RetailCloud.CustomerIdentity.Infrastructure.PostgresCustomerLinks>();
    builder.Services.AddSingleton<RetailCloud.CustomerIdentity.Application.IConsentCheck, RetailCloud.CustomerIdentity.Infrastructure.PostgresConsentCheck>();
    builder.Services.AddSingleton<RetailCloud.Notifications.Application.IConsentGate, RetailCloud.Workers.ConsentGate>();
}

builder.Services.AddSingleton<RetailCloud.Notifications.Infrastructure.NotificationDispatcher>();
if (builder.Configuration.GetValue<bool>("Notifications:DevChannel"))
{
    // Development only: a logging SMS channel; the real SMS/Bale adapters come with the provider contracts (X-03)
    builder.Services.AddSingleton<RetailCloud.Notifications.Application.INotificationChannel, RetailCloud.Notifications.Infrastructure.DevSmsChannel>();
}
else if (builder.Configuration["Notifications:Sms:BaseUrl"] is { Length: > 0 } smsUrl)
{
    // US-152: the provider's service line (X-03 supplies the contract); the key comes from the environment, never from the repository
    var sms = new RetailCloud.Notifications.Infrastructure.SmsProviderOptions(smsUrl, builder.Configuration["Notifications:Sms:ApiKey"] ?? "",
        builder.Configuration["Notifications:Sms:SenderLine"] ?? "");
    builder.Services.AddSingleton<RetailCloud.Notifications.Application.IRecipientAddressResolver>(sp =>
        sp.GetService<RetailCloud.CustomerIdentity.Application.ICustomerLinks>() is { } links
            ? new RetailCloud.Workers.GlobalCustomerResolver(sp.GetRequiredService<RetailCloud.BuildingBlocks.Application.IUnitOfWork>(), links)   // US-144: the number is read from the verified contact only when sending (DI-064)
            : new RetailCloud.Notifications.Infrastructure.NoAddressResolver());   // without the customer keys no number can be read: every message ends Undeliverable, honestly
    builder.Services.AddSingleton<RetailCloud.Notifications.Application.INotificationChannel>(sp => new RetailCloud.Notifications.Infrastructure.HttpSmsChannel(
        RetailCloud.BuildingBlocks.Infrastructure.EgressHttp.Create(builder.Configuration, TimeSpan.FromSeconds(10), smsUrl), sms, sp.GetRequiredService<RetailCloud.Notifications.Application.IRecipientAddressResolver>()));
}

builder.Services.AddSingleton<OracleRunner>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RetailCloud.Workers.FiscalYearRollover>();
builder.Services.AddSingleton<RetailCloud.Inventory.Infrastructure.StockMaintenance>();
builder.Services.AddHostedService<NightlyService>();
builder.Services.AddHostedService<ReservationExpiryService>();
builder.Services.AddHostedService<NotificationService>();
builder.Services.AddHostedService<OutboxRelayService>();

IHost host = builder.Build();
// Operator command (INV-001): `RetailCloud.Workers rebuild-stock <tenantId>` replays the ledger into the balances, then exits.
if (args is ["rebuild-stock", var tenantArg] && Guid.TryParse(tenantArg, out Guid tenantToRebuild))
{
    int corrected = await host.Services.GetRequiredService<RetailCloud.Inventory.Infrastructure.StockMaintenance>().RebuildAsync(tenantToRebuild, CancellationToken.None);
    Console.WriteLine($"balances corrected: {corrected}");
    return;
}

// Operator command (TEN-001.1): `RetailCloud.Workers setup-accounting <tenantId> [industry]` creates the chart of accounts,
// the role mapping and the current fiscal year's periods for a store that missed them (idempotent), then exits.
if (args is ["setup-accounting", var accountingTenantArg, ..] && Guid.TryParse(accountingTenantArg, out Guid accountingTenant))
{
    string industry = args.Length > 2 ? args[2] : "supermarket";
    await host.Services.GetRequiredService<IUnitOfWork>().ExecuteAsync(new FixedTenantContext(new RetailCloud.BuildingBlocks.Domain.TenantId(accountingTenant)),
        async (s, ct) =>
        {
            await new RetailCloud.Accounting.Infrastructure.TenantAccountingSetupConsumer().HandleAsync(s, new IntegrationEvent(Guid.CreateVersion7(),
                "platform.tenant-registered", 1, new RetailCloud.BuildingBlocks.Domain.TenantId(accountingTenant), DateTimeOffset.UtcNow, null, null,
                "operator", accountingTenant, System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    industryCode = industry, timeZone = "Asia/Tehran", registeredAt = DateTimeOffset.UtcNow,
                })), ct);
            return 0;
        }, CancellationToken.None);
    Console.WriteLine($"accounting set up for {accountingTenant} ({industry})");
    return;
}

await host.RunAsync();
