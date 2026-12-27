using Makaretu.Dns;

namespace AIOrchestrator.API;

/// <summary>
/// Finds PhoneMission on the local network through mDNS (<c>_phonemission._tcp.local</c>), used
/// when neither <see cref="Setup.PhoneMissionUrl"/> nor a local <c>PHONEMISSION_ROOT</c> is
/// configured. The answer (host, port) is cached for five minutes; a miss is cached for 30 seconds
/// so a missing instance does not cost a multicast round-trip on every call.
/// </summary>
public static class PhoneMissionDiscovery
{
    /// <summary>The mDNS service type advertised by PhoneMission's LAN API.</summary>
    public const string ServiceType = "_phonemission._tcp";

    private static readonly object Sync = new();
    private static (string host, int port)? _cached;
    private static DateTime _cachedAt = DateTime.MinValue;
    private static bool _devSkipLogged;
    private static readonly TimeSpan HitTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MissTtl = TimeSpan.FromSeconds(30);

    /// <summary>Clears the cached answer (tests).</summary>
    public static void ResetCache()
    {
        lock (Sync) { _cached = null; _cachedAt = DateTime.MinValue; }
    }

    /// <summary>The last discovered instance without starting a search (null when none or a miss).</summary>
    public static (string host, int port)? Cached
    {
        get { lock (Sync) return _cached; }
    }

    /// <summary>Finds a PhoneMission instance, or null when none answers within the timeout.</summary>
    public static (string host, int port)? Find(int timeoutMs = 3000)
    {
        // Development mode (AIOrchestrator.DevMode): no LAN discovery, so a test run never reaches
        // a real PhoneMission by accident — only an explicitly configured address (dev setup or the
        // tool's settings file in PersistentData\dev) is used.
        if (AIOrchestrator.DevMode.Enabled)
        {
            if (!_devSkipLogged)
            {
                _devSkipLogged = true;
                Log.LogStep("PhoneMissionDiscovery: mDNS discovery skipped — development mode (only an explicitly configured address is used)");
            }
            return null;
        }
        lock (Sync)
        {
            if (_cachedAt != DateTime.MinValue)
            {
                var ttl = _cached != null ? HitTtl : MissTtl;
                if (DateTime.UtcNow - _cachedAt < ttl) return _cached;
            }
        }
        try
        {
            using var mdns = new MulticastService();
            using var sd = new ServiceDiscovery(mdns);
            var found = new TaskCompletionSource<(string host, int port)>(TaskCreationOptions.RunContinuationsAsynchronously);
            sd.ServiceInstanceDiscovered += async (_, e) =>
            {
                try
                {
                    var answer = await sd.NameServer.ResolveAsync(new Question { Name = e.ServiceInstanceName, Type = DnsType.SRV }, null, CancellationToken.None).ConfigureAwait(false);
                    var srv = answer.Answers.OfType<SRVRecord>().FirstOrDefault();
                    if (srv == null) return;
                    var aRecord = answer.Answers.OfType<ARecord>().Concat(answer.AdditionalRecords.OfType<ARecord>())
                        .FirstOrDefault(a => a.Name == srv.Target);
                    if (aRecord == null)
                    {
                        var aAnswer = await sd.NameServer.ResolveAsync(new Question { Name = srv.Target, Type = DnsType.A }, null, CancellationToken.None).ConfigureAwait(false);
                        aRecord = aAnswer.Answers.OfType<ARecord>().Concat(aAnswer.AdditionalRecords.OfType<ARecord>()).FirstOrDefault();
                    }
                    var host = aRecord?.Address?.ToString() ?? srv.Target.ToString().TrimEnd('.');
                    found.TrySetResult((host, srv.Port));
                }
                catch { /* another instance or an incomplete answer: keep waiting */ }
            };
            mdns.NetworkInterfaceDiscovered += (_, _) =>
            {
                try { sd.QueryServiceInstances(ServiceType); } catch { }
            };
            mdns.Start();
            sd.QueryServiceInstances(ServiceType);
            if (found.Task.Wait(timeoutMs))
            {
                var result = found.Task.Result;
                lock (Sync) { _cached = result; _cachedAt = DateTime.UtcNow; }
                Log.LogStep($"PhoneMissionDiscovery: found http://{result.host}:{result.port}");
                return result;
            }
        }
        catch (Exception ex)
        {
            Log.LogStep($"PhoneMissionDiscovery: mDNS search failed ({ex.Message})");
        }
        lock (Sync) { _cached = null; _cachedAt = DateTime.UtcNow; }
        return null;
    }
}
