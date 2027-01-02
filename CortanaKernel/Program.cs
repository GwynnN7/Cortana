using CortanaKernel.Api;
using CortanaKernel.Api.Endpoints;
using CortanaKernel.Application;
using CortanaKernel.Domain.Activity;
using CortanaKernel.Domain.Ai;
using CortanaKernel.Domain.Automation;
using CortanaKernel.Domain.Common;
using CortanaKernel.Domain.Fabric;
using CortanaKernel.Domain.History;
using CortanaKernel.Domain.Notes;
using CortanaKernel.Domain.Notifications;
using CortanaKernel.Domain.Scheduling;
using CortanaKernel.Domain.Services;
using CortanaKernel.Domain.Settings;
using CortanaKernel.Domain.Volition;
using CortanaKernel.Infrastructure.Ai;
using CortanaKernel.Infrastructure.Gpio;
using CortanaKernel.Infrastructure.Network;
using CortanaKernel.Infrastructure.Persistence;
using CortanaKernel.Infrastructure.Process;
using CortanaKernel.Infrastructure.Push;
using CortanaKernel.Infrastructure.Raspberry;
using CortanaLib.Contracts;
using CortanaLib.Primitives;
using CortanaLib.Runtime;
using Scalar.AspNetCore;

CortanaEnvironment.Load();
Log.Write("Kernel", "Booting");

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(options =>
{
	options.SerializerOptions.PropertyNamingPolicy = CortanaEnvironment.WireJson.PropertyNamingPolicy;
	options.SerializerOptions.PropertyNameCaseInsensitive = true;
	foreach (System.Text.Json.Serialization.JsonConverter converter in CortanaEnvironment.WireJson.Converters)
		options.SerializerOptions.Converters.Add(converter);
});
builder.Services.AddLogging(logging => logging.ClearProviders().AddSimpleConsole().SetMinimumLevel(LogLevel.Error));
builder.Services.AddCors(options => options.AddPolicy("Cortana", policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

// ---------- domain ----------
builder.Services.AddSingleton<IEventBus, EventBus>();
builder.Services.AddSingleton<IModuleSettingsRepository, JsonModuleSettingsRepository>();
builder.Services.AddSingleton<KernelModules>();
builder.Services.AddSingleton<IKernelModule, AiModule>();
builder.Services.AddFeatureModules();
builder.Services.AddSingleton<ConnectionServer>();
builder.Services.AddSingleton<MemoryMaintenance>();
builder.Services.AddSingleton<WarningMonitor>();
builder.Services.AddSingleton<IFabricRepository, JsonFabricRepository>();
builder.Services.AddSingleton<Fabric>();
builder.Services.AddSingleton<WarningState>();
builder.Services.AddSingleton<IBindRepository, JsonBindRepository>();
builder.Services.AddSingleton<BindStore>();
builder.Services.AddSingleton<IWarningRepository, JsonWarningRepository>();
builder.Services.AddSingleton<WarningStore>();
builder.Services.AddSingleton<JsonLayoutRepository>();
builder.Services.AddSingleton<INoteRepository, JsonNoteRepository>();
builder.Services.AddSingleton<IRhythmRepository, JsonRhythmRepository>();
builder.Services.AddSingleton<NoteStore>();
builder.Services.AddSingleton<ActivityRegistry>();
builder.Services.AddSingleton<IMemoryRepository, JsonMemoryRepository>();
builder.Services.AddSingleton<MemoryStore>();
builder.Services.AddSingleton<IVolitionRepository, JsonVolitionRepository>();
builder.Services.AddSingleton<VolitionStore>();
builder.Services.AddSingleton<VolitionService>();
builder.Services.AddSingleton<NotificationLog>();
builder.Services.AddSingleton<INotificationRepository, JsonNotificationRepository>();
builder.Services.AddSingleton<INotificationRoutingRepository, JsonNotificationRoutingRepository>();
builder.Services.AddSingleton<NotificationRoutingStore>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<AiSettingsStore>();
builder.Services.AddSingleton<DayNightClock>();
builder.Services.AddSingleton<AutomationEngine>();

// ---------- infrastructure ----------
builder.Services.AddSingleton<RaspberryHost>();
builder.Services.AddSingleton<IHostMachine>(provider => provider.GetRequiredService<RaspberryHost>());
builder.Services.AddSingleton<GpioDeviceController>();
builder.Services.AddSingleton<IChannelWriter>(services => services.GetRequiredService<GpioDeviceController>());
builder.Services.AddSingleton<RaspberryDisplayWriter>();
builder.Services.AddSingleton<IChannelWriter>(services => services.GetRequiredService<RaspberryDisplayWriter>());
builder.Services.AddSingleton<IBacklightMemory>(services => services.GetRequiredService<RaspberryDisplayWriter>());
builder.Services.AddSingleton<RaspberryLedWriter>();
builder.Services.AddSingleton<IChannelWriter>(services => services.GetRequiredService<RaspberryLedWriter>());
builder.Services.AddSingleton<IChannelWriter, StationChannelWriter>();
builder.Services.AddSingleton<IServiceSupervisor, SystemdSupervisor>();
builder.Services.AddSingleton<ISettingsRepository, JsonSettingsRepository>();
builder.Services.AddSingleton<IAiSettingsRepository, JsonAiSettingsRepository>();
builder.Services.AddSingleton<IScheduleRepository, JsonScheduleRepository>();
builder.Services.AddSingleton<IConversationRepository, JsonConversationRepository>();
builder.Services.AddSingleton<IHistoryRepository, CsvHistoryRepository>();
builder.Services.AddSingleton<DesktopComputerEndpoint>();
builder.Services.AddSingleton<IComputerEndpoint>(provider => provider.GetRequiredService<DesktopComputerEndpoint>());
builder.Services.AddSingleton<StationSource>();
builder.Services.AddSingleton<ModelCatalogue>();
builder.Services.AddSingleton<AiPromptStore>();
builder.Services.AddSingleton<IDecisionClient, GeminiDecisionClient>();
builder.Services.AddSingleton<IAiProvider, GeminiProvider>();
builder.Services.AddSingleton<StatusLineService>();
builder.Services.AddSingleton(provider => new Lazy<StatusLineService>(provider.GetRequiredService<StatusLineService>));
builder.Services.AddSingleton<PushService>();
builder.Services.AddSingleton(provider => new Lazy<PushService>(provider.GetRequiredService<PushService>));
builder.Services.AddSingleton(provider => new Lazy<SnapshotService>(provider.GetRequiredService<SnapshotService>));
builder.Services.AddSingleton(provider => new Lazy<ScheduleService>(provider.GetRequiredService<ScheduleService>));
builder.Services.AddSingleton(provider => new Lazy<VolitionService>(provider.GetRequiredService<VolitionService>));
builder.Services.AddSingleton(provider => new Lazy<AiService>(provider.GetRequiredService<AiService>));
builder.Services.AddSingleton(provider => new Lazy<SensorService>(provider.GetRequiredService<SensorService>));
builder.Services.AddSingleton(provider => new Lazy<MemoryStore>(provider.GetRequiredService<MemoryStore>));
builder.Services.AddSingleton(provider => new Lazy<NoteStore>(provider.GetRequiredService<NoteStore>));
builder.Services.AddSingleton(provider => new Lazy<AutomationService>(provider.GetRequiredService<AutomationService>));

// ---------- application ----------
builder.Services.AddSingleton<StateBroadcaster>();
builder.Services.AddSingleton<IComputerPresence, ComputerPresenceService>();
builder.Services.AddSingleton<IAutomationWorld, AutomationWorld>();
builder.Services.AddSingleton<IAutomationEffects, AutomationEffects>();
builder.Services.AddSingleton(provider => new Lazy<DeviceService>(provider.GetRequiredService<DeviceService>));
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton(provider => new Lazy<NotificationService>(provider.GetRequiredService<NotificationService>));
builder.Services.AddSingleton<DeviceService>();
builder.Services.AddSingleton<SensorService>();
builder.Services.AddSingleton<SettingsService>();
builder.Services.AddSingleton<ServiceControlService>();
builder.Services.AddSingleton<SnapshotService>();
builder.Services.AddSingleton<CapabilityRegistry>();
builder.Services.AddSingleton<AiService>();

builder.Services.AddSingleton<INotificationSink, WebPushSink>();
builder.Services.AddSingleton<INotificationSink, DesktopNotificationSink>();
builder.Services.AddSingleton<INotificationSink>(provider =>
	new StreamNotificationSink(NotificationChannel.Kiosk, provider.GetRequiredService<StateBroadcaster>()));
builder.Services.AddSingleton<INotificationSink>(provider =>
	new StreamNotificationSink(NotificationChannel.Android, provider.GetRequiredService<StateBroadcaster>()));
builder.Services.AddSingleton<INotificationSink>(provider =>
	new StreamNotificationSink(NotificationChannel.Telegram, provider.GetRequiredService<StateBroadcaster>()));
builder.Services.AddSingleton<INotificationSink>(provider =>
	new StreamNotificationSink(NotificationChannel.Discord, provider.GetRequiredService<StateBroadcaster>()));

// ---------- long-running work ----------
builder.Services.AddSingleton<AutomationService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IntegrationHealth>();
builder.Services.AddSingleton<ScheduleService>();
builder.Services.AddSingleton<MetricsService>();
builder.Services.AddSingleton<HistoryService>();
builder.Services.AddHostedService<ServiceHealthMonitor>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<KernelModules>());

WebApplication app = builder.Build();
app.Urls.Add($"http://*:{CortanaEnvironment.Require("CORTANA_API_PORT")}");

ApiKeyGate gate = ApiKeyGate.FromEnvironment();

app.UseRouting();
app.UseCors("Cortana");
app.UseCortanaApiAccess(gate);
app.UseModuleAccess();

app.MapOpenApi().Access(ApiAccess.Public);
app.MapScalarApiReference().Access(ApiAccess.Public);

app.MapHomeEndpoints();
app.MapDeviceEndpoints();
app.MapAutomationEndpoints();
app.MapSensorEndpoints();
app.MapSettingEndpoints();
app.MapMachineEndpoints();
app.MapServiceEndpoints();
app.MapScheduleEndpoints();
app.MapAiEndpoints();
app.MapHistoryEndpoints();
app.MapNotificationEndpoints();
app.MapNoteEndpoints();
app.MapFabric();
app.MapModules();

// Build the route graph now to catch bad endpoints
try
{
	foreach (EndpointDataSource source in ((IEndpointRouteBuilder)app).DataSources)
		_ = source.Endpoints;
}
catch (Exception ex)
{
	Log.Error("Api", $"The route graph is invalid, refusing to start: {ex.Message}");
	throw;
}

app.Services.GetRequiredService<StateBroadcaster>();
app.Services.GetRequiredService<SettingsService>();
Log.Write("Kernel", "Online");

await app.RunAsync();
Log.Write("Kernel", "Stopped");
return;
