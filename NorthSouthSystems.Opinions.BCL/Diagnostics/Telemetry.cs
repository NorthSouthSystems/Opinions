using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace NorthSouthSystems.Diagnostics;

public sealed class Telemetry
{
    // We use a single Meter for all NorthSouthSystems libraries in order to group common operations together.
    //
    // If we choose to expose this publicly so that consumers can declare their own metrics, beware that doing so
    // naively will allow consumers to call Meter.Dispose() - breaking things badly.
    internal static Meter Meter { get; } = new(nameof(NorthSouthSystems));

    internal static class Metrics
    {
        private static Counter<long> CreateCounter(string suffix) =>
            Meter.CreateCounter<long>(
                string.Create(InvariantCulture, $"{nameof(NorthSouthSystems)}.{suffix}"));

        internal static Counter<long> CacheGetOps { get; } = CreateCounter("Cache.Get.Ops");
        internal static Counter<long> CacheGetItems { get; } = CreateCounter("Cache.Get.Items");

        internal static Counter<long> CacheStaleOps { get; } = CreateCounter("Cache.Stale.Ops");

        internal static Counter<long> CacheMissOps { get; } = CreateCounter("Cache.Miss.Ops");
        internal static Counter<long> CacheMissItems { get; } = CreateCounter("Cache.Miss.Items");

        internal static Counter<long> CacheSetOps { get; } = CreateCounter("Cache.Set.Ops");
        internal static Counter<long> CacheSetItems { get; } = CreateCounter("Cache.Set.Items");

        internal static Counter<long> PollExecuteOps { get; } = CreateCounter("Poll.Execute.Ops");
    }

    // We use an ActivitySource per NorthSouthSystems library so that they each "owns" their spans.
    // ActivitySource is IDisposable, so we explicitly lock to not create any duplicate / unnecessary copies.
    private static readonly Lock SourcesLock = new();
    private static readonly Dictionary<Assembly, ActivitySource> SourcesByAssembly = new();

    private static ActivitySource GetSource(Assembly assembly)
    {
        lock (SourcesLock)
        {
            if (!SourcesByAssembly.TryGetValue(assembly, out var source))
            {
                source = new(Throw.IfNullOrWhiteSpace(assembly.GetName().Name));

                SourcesByAssembly.Add(assembly, source);
            }

            return source;
        }
    }

    public static Telemetry For<T>() => For(typeof(T));
    public static Telemetry For(Type type) => ByType.GetOrAdd(Throw.IfNull(type), static t => new(t));

    private static readonly ConcurrentDictionary<Type, Telemetry> ByType = new();

    private Telemetry(Type type)
    {
        Type = type;
        Source = GetSource(type.Assembly);

        Cache = new(this);
        Poll = new(this);
    }

    internal Type Type { get; }
    internal ActivitySource Source { get; }

    public Activity? Start([CallerMemberName] string memberName = null!) =>
        Source.HasListeners()
            ? Source.StartActivity(string.Create(InvariantCulture, $"{Type.Name}.{memberName}"))
            : null;

    public TelemetryForCache Cache { get; }
    public TelemetryForPoll Poll { get; }
}

public sealed class TelemetryForCache
{
    internal TelemetryForCache(Telemetry telemetry)
    {
        Get = new(telemetry, nameof(Get), Telemetry.Metrics.CacheGetOps, Telemetry.Metrics.CacheGetItems);
        Stale = new(telemetry, nameof(Stale), Telemetry.Metrics.CacheStaleOps, null);
        Miss = new(telemetry, nameof(Miss), Telemetry.Metrics.CacheMissOps, Telemetry.Metrics.CacheMissItems);
        Set = new(telemetry, nameof(Set), Telemetry.Metrics.CacheSetOps, Telemetry.Metrics.CacheSetItems);
    }

    public TelemetryForCountedOperation Get { get; }
    public TelemetryForCountedOperation Stale { get; }
    public TelemetryForCountedOperation Miss { get; }
    public TelemetryForCountedOperation Set { get; }
}

public sealed class TelemetryForPoll
{
    internal TelemetryForPoll(Telemetry telemetry) =>
        Execute = new(telemetry, nameof(Execute), Telemetry.Metrics.PollExecuteOps, null);

    public TelemetryForCountedOperation Execute { get; }
}

public sealed class TelemetryForCountedOperation
{
    private readonly KeyValuePair<string, object?> _typeFullNameTag;
    private readonly Counter<long> _ops;
    private readonly Counter<long>? _items;

    private readonly ActivitySource _source;
    private readonly string _activityName;

    internal TelemetryForCountedOperation(
        Telemetry telemetry,
        string operation,
        Counter<long> ops,
        Counter<long>? items)
    {
        _typeFullNameTag = new("NorthSouthSystems.TypeFullName", telemetry.Type.FullName);
        _ops = ops;
        _items = items;

        _source = telemetry.Source;
        _activityName = string.Create(InvariantCulture, $"{telemetry.Type.Name}.{operation}");
    }

    public void Record(int count = 1)
    {
        MetricsAdd(count);
        SetTag(Activity.Current, count);
    }

    public Activity? RecordAndStart(int count = 1)
    {
        MetricsAdd(count);
        return SetTag(_source.StartActivity(_activityName), count);
    }

    private void MetricsAdd(int count)
    {
        Throw.IfNegative(count);

        if (_items is null)
            Throw.IfNotEqual(count, 1);

        _ops.Add(1, _typeFullNameTag);
        _items?.Add(count, _typeFullNameTag);
    }

    private Activity? SetTag(Activity? activity, int count)
    {
        if (_items is not null && activity?.IsAllDataRequested == true)
            activity.SetTag("NorthSouthSystems.Items", count);

        return activity;
    }
}
