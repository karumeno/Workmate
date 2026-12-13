using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Workmate.Plugin.Abstractions;

namespace Workmate;

internal sealed class ModuleServiceProvider(IReadOnlyDictionary<Type, object> services) : IServiceProvider
{
    public object? GetService(Type serviceType) => services.TryGetValue(serviceType, out var service) ? service : null;
}

internal sealed class AppModuleContext(LocalPaths paths, MailStore store, IServiceProvider services) : IModuleContext
{
    public string DataRoot => paths.Root;
    public string AttachmentRoot => paths.AttachmentDirectory;
    public string TemporaryRoot => paths.TempDirectory;
    public IServiceProvider Services => services;

    public ValueTask AuditAsync(string moduleId, string operation, string status, string? detail = null, CancellationToken cancellationToken = default) =>
        new(store.RecordModuleAuditAsync(moduleId, operation, status, detail, cancellationToken));
}

internal abstract class KnowledgeModuleBase(ModuleDescriptor descriptor) : IKnowledgeModule
{
    protected IModuleContext? Context { get; private set; }
    protected ModuleState State { get; set; } = ModuleState.Discovered;
    public ModuleDescriptor Descriptor { get; } = descriptor;

    public virtual ValueTask InitializeAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        Context = context;
        State = ModuleState.Initialized;
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask StartAsync(CancellationToken cancellationToken)
    {
        State = ModuleState.Running;
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask StopAsync(CancellationToken cancellationToken)
    {
        State = ModuleState.Stopped;
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask<ModuleHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new ModuleHealth(State is ModuleState.Running or ModuleState.Reserved, State, State.ToString(), DateTimeOffset.Now));
}

internal sealed class DelegateKnowledgeModule(
    ModuleDescriptor descriptor,
    Func<CancellationToken, ValueTask>? start = null,
    Func<CancellationToken, ValueTask>? stop = null,
    Func<CancellationToken, ValueTask<ModuleHealth>>? health = null) : KnowledgeModuleBase(descriptor)
{
    public override async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        if (start is not null) await start(cancellationToken);
        State = ModuleState.Running;
    }

    public override async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        if (stop is not null) await stop(cancellationToken);
        State = ModuleState.Stopped;
    }

    public override ValueTask<ModuleHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        health?.Invoke(cancellationToken) ?? base.CheckHealthAsync(cancellationToken);
}

internal sealed class ReservedKnowledgeModule(ModuleDescriptor descriptor, string message) : KnowledgeModuleBase(descriptor)
{
    public override ValueTask StartAsync(CancellationToken cancellationToken)
    {
        State = ModuleState.Reserved;
        return ValueTask.CompletedTask;
    }

    public override ValueTask<ModuleHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new ModuleHealth(true, ModuleState.Reserved, message, DateTimeOffset.Now));
}

internal sealed class ModuleHost(IReadOnlyList<IKnowledgeModule> modules, AppModuleContext context, MailStore store) : IAsyncDisposable
{
    private readonly List<IKnowledgeModule> _started = [];
    public IReadOnlyList<IKnowledgeModule> Modules => modules;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var duplicate = modules.GroupBy(x => x.Descriptor.Id, StringComparer.OrdinalIgnoreCase).FirstOrDefault(x => x.Count() > 1);
        if (duplicate is not null) throw new InvalidOperationException($"Duplicate module id: {duplicate.Key}");
        await store.RegisterModulesAsync(modules.Select(x => x.Descriptor).ToArray(), cancellationToken);

        foreach (var module in modules.Where(x => x.Descriptor.EnabledByDefault))
        {
            try
            {
                await module.InitializeAsync(context, cancellationToken);
                await module.StartAsync(cancellationToken);
                _started.Add(module);
                await context.AuditAsync(module.Descriptor.Id, "start", "completed", cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                await context.AuditAsync(module.Descriptor.Id, "start", "failed", ex.Message, cancellationToken);
                throw;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        for (var index = _started.Count - 1; index >= 0; index--)
        {
            var module = _started[index];
            try
            {
                await module.StopAsync(cancellationToken);
                await context.AuditAsync(module.Descriptor.Id, "stop", "completed", cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                await context.AuditAsync(module.Descriptor.Id, "stop", "failed", ex.Message, cancellationToken);
            }
        }
        _started.Clear();
    }

    public async Task<IReadOnlyList<(ModuleDescriptor Descriptor, ModuleHealth Health)>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<(ModuleDescriptor, ModuleHealth)>();
        foreach (var module in modules)
            result.Add((module.Descriptor, await module.CheckHealthAsync(cancellationToken)));
        return result;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}

internal sealed class PluginLoadContext(string pluginAssemblyPath) : AssemblyLoadContext(isCollectible: true)
{
    private readonly AssemblyDependencyResolver _resolver = new(pluginAssemblyPath);
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name == typeof(IKnowledgeModule).Assembly.GetName().Name) return typeof(IKnowledgeModule).Assembly;
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }
}

internal sealed record ExternalPluginManifest(string Id, string EntryAssembly, string EntryType, string ContractVersion, bool Enabled = true);

internal static class ExternalPluginDiscovery
{
    public static IReadOnlyList<IKnowledgeModule> Discover(string pluginsDirectory)
    {
        if (!Directory.Exists(pluginsDirectory)) return [];
        var modules = new List<IKnowledgeModule>();
        foreach (var manifestPath in Directory.EnumerateFiles(pluginsDirectory, "plugin.json", SearchOption.AllDirectories))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<ExternalPluginManifest>(File.ReadAllText(manifestPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (manifest is null || !manifest.Enabled || !manifest.ContractVersion.StartsWith(PluginContract.MajorVersion + ".", StringComparison.Ordinal)) continue;
                var assemblyPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(manifestPath)!, manifest.EntryAssembly));
                var loadContext = new PluginLoadContext(assemblyPath);
                var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
                var type = assembly.GetType(manifest.EntryType, throwOnError: true)!;
                if (Activator.CreateInstance(type) is IKnowledgeModule module && module.Descriptor.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
                    modules.Add(module);
            }
            catch
            {
                // A broken external plugin must not prevent the personal knowledge base from starting.
            }
        }
        return modules;
    }
}
