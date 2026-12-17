using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading;

namespace FastBuilder
{
    /// <summary>Mide CPU total, CPU de GeneXus (MSBuild + daemons + csc) y CPU del SQL Server de la KB, más RAM libre.</summary>
    class ResourceMonitor : IDisposable
    {
        readonly int cores = Environment.ProcessorCount;
        PerformanceCounter cpuTotal, ramFree, sqlCpu;
        int sqlPid;
        string sqlService;
        readonly Dictionary<int, TimeSpan> lastCpu = new Dictionary<int, TimeSpan>();
        DateTime lastSample = DateTime.MinValue;
        DateTime since = DateTime.MaxValue;
        Timer timer;
        static readonly string[] GxProcs = { "MSBuild", "csc", "GXExec" };

        public double CpuTotal = double.NaN, CpuGx = double.NaN, CpuSql = double.NaN, RamFreeMb = double.NaN;
        public int GxProcessCount;

        public ResourceMonitor(string sqlServerInstance)
        {
            try { cpuTotal = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuTotal.NextValue(); } catch { cpuTotal = null; }
            try { ramFree = new PerformanceCounter("Memory", "Available MBytes"); } catch { ramFree = null; }
            try
            {
                var parts = (sqlServerInstance ?? "").Split('\\');
                var host = parts[0].Trim();
                bool local = host == "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
                if (local)
                {
                    sqlService = parts.Length > 1 && parts[1].Length > 0 && !parts[1].Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "MSSQL$" + parts[1] : "MSSQLSERVER";
                    using (var s = new ManagementObjectSearcher($"SELECT ProcessId FROM Win32_Service WHERE Name='{sqlService.Replace("'", "''")}'"))
                        foreach (ManagementObject mo in s.Get()) sqlPid = Convert.ToInt32(mo["ProcessId"]);
                }
            }
            catch { sqlPid = 0; }
            timer = new Timer(_ => Sample(), null, 500, 2000);
        }

        /// <summary>Desde cuándo contar procesos MSBuild como "del build" (para no sumar los del IDE).</summary>
        public void TrackFrom(DateTime t) { since = t.AddSeconds(-5); lock (lastCpu) lastCpu.Clear(); }
        public void StopTracking() { since = DateTime.MaxValue; }

        void Sample()
        {
            try
            {
                var now = DateTime.Now;
                if (cpuTotal != null) CpuTotal = cpuTotal.NextValue();
                if (ramFree != null) RamFreeMb = ramFree.NextValue();

                // CPU de los procesos del build
                double secs = lastSample == DateTime.MinValue ? 0 : (now - lastSample).TotalSeconds;
                double used = 0;
                int count = 0;
                lock (lastCpu)
                {
                    var alive = new HashSet<int>();
                    foreach (var name in GxProcs)
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try
                            {
                                if (p.StartTime < since) continue;
                                var c = p.TotalProcessorTime;
                                alive.Add(p.Id);
                                count++;
                                TimeSpan prev;
                                if (lastCpu.TryGetValue(p.Id, out prev)) used += (c - prev).TotalSeconds;
                                lastCpu[p.Id] = c;
                            }
                            catch { }
                            finally { p.Dispose(); }
                        }
                    foreach (var k in lastCpu.Keys.Where(k => !alive.Contains(k)).ToList()) lastCpu.Remove(k);
                }
                GxProcessCount = count;
                CpuGx = secs > 0 && since != DateTime.MaxValue ? Math.Min(100, used / secs / cores * 100) : double.NaN;

                // CPU del SQL Server de la KB (por contador de rendimiento: sirve aunque sea un servicio)
                if (sqlPid > 0)
                {
                    if (sqlCpu == null) sqlCpu = FindProcessCounter(sqlPid);
                    if (sqlCpu != null)
                    {
                        try { CpuSql = Math.Min(100, sqlCpu.NextValue() / cores); }
                        catch { sqlCpu = null; CpuSql = double.NaN; }
                    }
                }
                lastSample = now;
            }
            catch { }
        }

        static PerformanceCounter FindProcessCounter(int pid)
        {
            try
            {
                var cat = new PerformanceCounterCategory("Process");
                foreach (var inst in cat.GetInstanceNames().Where(n => n.StartsWith("sqlservr", StringComparison.OrdinalIgnoreCase)))
                {
                    using (var idc = new PerformanceCounter("Process", "ID Process", inst, true))
                        if ((int)idc.RawValue == pid)
                        {
                            var c = new PerformanceCounter("Process", "% Processor Time", inst, true);
                            c.NextValue();
                            return c;
                        }
                }
            }
            catch { }
            return null;
        }

        public void Dispose()
        {
            timer?.Dispose();
            cpuTotal?.Dispose();
            ramFree?.Dispose();
            sqlCpu?.Dispose();
        }
    }
}
