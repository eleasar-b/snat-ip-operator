using KubeOps.Abstractions.Builder;
using KubeOps.Operator;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using SnatIpOperator;
using SnatIpOperator.Configuration;
using SnatIpOperator.Controllers;
using SnatIpOperator.Entities;
using SnatIpOperator.Finalizers;
using SnatIpOperator.Firewall;
using SnatIpOperator.Kubernetes;

var builder = Host.CreateApplicationBuilder(args);

// Configuration from the ConfigMap rendered by the Helm chart (charts/snat-ip-operator), mounted as config/appsettings.json
builder.Configuration.AddJsonFile(
    Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json"),
    optional: true,
    reloadOnChange: false);

builder.Services
    .AddOptions<SnatOperatorOptions>()
    .Bind(builder.Configuration.GetSection(SnatOperatorOptions.Section))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ISnatProviderRegistry, SnatProviderRegistry>();
builder.Services.AddScoped<FinalizerPatcher>();
builder.Services.AddScoped<SnatAllocationService>();

builder.Services
    .AddKubernetesOperator(settings => settings
        .WithName("snat-ip-operator")
        .WithFieldManager("snat-ip-operator")
        .WithLeaderElection(LeaderElectionType.Single)
        // Annotation changes do not bump metadata.generation; without ByResourceVersion the operator would miss them.
        .WithReconcileStrategy(ReconcileStrategy.ByResourceVersion)
        // Finalizer only on annotated pools, and only via JSON patch (see FinalizerPatcher).
        .WithAutoAttachFinalizers(false)
        .WithAutoDetachFinalizers(false))
    .AddController<CiliumPodIpPoolController, V2Alpha1CiliumPodIpPool>()
    .AddController<SnatIpPoolController, V1Alpha1SnatIpPool>()
    .AddFinalizer<CiliumPodIpPoolFinalizer, V2Alpha1CiliumPodIpPool>(Constants.Finalizer);

using var host = builder.Build();
await host.RunAsync();
