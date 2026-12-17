using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FastBuilder
{
    static class Sql
    {
        public static DataTable Query(string cs, string sql, int timeoutSec, params SqlParameter[] ps)
        {
            using (var cn = new SqlConnection(cs))
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = sql;
                cmd.CommandTimeout = timeoutSec;
                if (ps != null && ps.Length > 0) cmd.Parameters.AddRange(ps);
                cn.Open();
                var dt = new DataTable();
                using (var rd = cmd.ExecuteReader()) dt.Load(rd);
                return dt;
            }
        }

        public static object Scalar(string cs, string sql, params SqlParameter[] ps)
        {
            using (var cn = new SqlConnection(cs))
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = sql;
                cmd.CommandTimeout = 60;
                if (ps != null && ps.Length > 0) cmd.Parameters.AddRange(ps);
                cn.Open();
                var v = cmd.ExecuteScalar();
                return v == DBNull.Value ? null : v;
            }
        }

        public static void Exec(string cs, string sql)
        {
            using (var cn = new SqlConnection(cs))
            using (var cmd = cn.CreateCommand())
            {
                cmd.CommandText = sql;
                cmd.CommandTimeout = 120;
                cn.Open();
                cmd.ExecuteNonQuery();
            }
        }
    }

    static class Fmt
    {
        static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");

        public static string Dur(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes:00} min";
            if (t.TotalMinutes >= 1) return $"{t.Minutes} min {t.Seconds:00} s";
            return $"{t.Seconds} s";
        }

        public static string Dur(double secs) => Dur(TimeSpan.FromSeconds(Math.Max(0, secs)));

        public static string Clock(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        }

        public static string Num(long n) => n.ToString("N0", Es);

        public static string Local(DateTime? utc)
        {
            if (!utc.HasValue) return "";
            var l = utc.Value.ToLocalTime();
            return l.Date == DateTime.Today ? l.ToString("HH:mm") : l.ToString("dd/MM HH:mm");
        }
    }

    /// <summary>Preferencias del usuario en %APPDATA%\FastBuilder\settings.txt (clave=valor).</summary>
    class Settings
    {
        readonly string file;
        readonly Dictionary<string, string> v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Settings()
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FastBuilder");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, "settings.txt");
            if (File.Exists(file))
                foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) v[line.Substring(0, i)] = line.Substring(i + 1);
                }
        }

        public string this[string key]
        {
            get { string s; return v.TryGetValue(key, out s) ? s : null; }
            set { v[key] = value ?? ""; Save(); }
        }

        public List<string> Recent
        {
            get { return (this["Recientes"] ?? "").Split('|').Where(s => s.Length > 0).ToList(); }
        }

        public void AddRecent(string kb)
        {
            var l = Recent.Where(s => !string.Equals(s, kb, StringComparison.OrdinalIgnoreCase)).ToList();
            l.Insert(0, kb);
            this["Recientes"] = string.Join("|", l.Take(10));
        }

        void Save()
        {
            try { File.WriteAllLines(file, v.Select(kv => kv.Key + "=" + kv.Value), Encoding.UTF8); } catch { }
        }
    }

    static class ProcUtil
    {
        public static void KillTree(int pid)
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo("taskkill", "/PID " + pid + " /T /F")
                { CreateNoWindow = true, UseShellExecute = false });
                if (p != null) p.WaitForExit(15000);
            }
            catch { }
        }

        public static Encoding ConsoleEncoding()
        {
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch { return Encoding.Default; }
        }

        public static string XmlEsc(string s) => System.Security.SecurityElement.Escape(s ?? "");
    }

    /// <summary>Carpeta de datos por KB: %LOCALAPPDATA%\FastBuilder\&lt;KB&gt;\ (logs e historial).</summary>
    static class DataDir
    {
        public static string For(string kbName)
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastBuilder", kbName);
            Directory.CreateDirectory(Path.Combine(d, "logs"));
            return d;
        }
    }
}
