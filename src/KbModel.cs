using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace FastBuilder
{
    /// <summary>Un ambiente (modelo destino) de la KB, leído de model.ini.</summary>
    class EnvInfo
    {
        public string KbDir;
        public int ModelId;
        public string Name;
        public string TargetPath;
        public int GenId;
        public string Compiler;
        public DateTime LastActivityUtc;

        public string TargetDir => Path.Combine(KbDir, TargetPath);
        public string WebDir => Path.Combine(TargetDir, "web");
        public string SpcDir => Path.Combine(KbDir, "GXSPC" + ModelId, "GEN" + GenId);
        public string PerfFile => Path.Combine(KbDir, "Perf_" + ModelId + ".dat");

        public override string ToString() => $"{Name}   →  {TargetPath}\\web";
    }

    class KbInfo
    {
        public string Dir;
        public string Name;
        public string DbName;
        public string SqlServer;
        public bool Integrated = true;
        public List<EnvInfo> Envs = new List<EnvInfo>();

        public string ConnectionString =>
            $"Server={SqlServer};Database={DbName};Integrated Security=true;Application Name=FastBuilder;Connect Timeout=15";

        public string MasterConnectionString =>
            $"Server={SqlServer};Database=master;Integrated Security=true;Application Name=FastBuilder;Connect Timeout=15";

        public EnvInfo GuessActiveEnv() => Envs.OrderByDescending(e => e.LastActivityUtc).FirstOrDefault();

        public static bool IsKbDir(string dir) =>
            !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "knowledgebase.connection")) && File.Exists(Path.Combine(dir, "model.ini"));

        public static KbInfo Load(string dir)
        {
            dir = dir.TrimEnd('\\');
            if (!IsKbDir(dir))
                throw new Exception("La carpeta no parece una KB de GeneXus (faltan knowledgebase.connection o model.ini):\n" + dir);

            var kb = new KbInfo { Dir = dir, Name = Path.GetFileName(dir) };
            var x = XDocument.Load(Path.Combine(dir, "knowledgebase.connection")).Root;
            Func<string, string> get = n => x.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, n, StringComparison.OrdinalIgnoreCase))?.Value?.Trim();
            kb.DbName = get("DBName");
            kb.SqlServer = get("ServerInstance");
            kb.Integrated = !string.Equals(get("IntegratedSecurity"), "False", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(kb.DbName) || string.IsNullOrEmpty(kb.SqlServer))
                throw new Exception("knowledgebase.connection no tiene DBName/ServerInstance.");
            if (!kb.Integrated)
                throw new Exception("Esta KB usa autenticación SQL; por ahora el programa solo soporta seguridad integrada de Windows.");

            kb.Envs = ParseModelIni(dir);
            if (kb.Envs.Count == 0)
                throw new Exception("No encontré ambientes con carpeta de destino en model.ini.");
            return kb;
        }

        static List<EnvInfo> ParseModelIni(string dir)
        {
            var models = new Dictionary<int, EnvInfo>();
            var compilers = new Dictionary<int, string>();
            int curModel = -1, curPref = -1;
            var seen = new HashSet<string>();
            var reModel = new Regex(@"^\[MODEL (\d+)\]$");
            var rePref = new Regex(@"^\[PREFERENCES (\d+)( \d+)?\]$");

            foreach (var raw in File.ReadAllLines(Path.Combine(dir, "model.ini")))
            {
                var line = raw.Trim();
                if (line.StartsWith("["))
                {
                    curModel = curPref = -1;
                    seen.Clear();
                    var m = reModel.Match(line);
                    if (m.Success)
                    {
                        curModel = int.Parse(m.Groups[1].Value);
                        if (!models.ContainsKey(curModel)) models[curModel] = new EnvInfo { KbDir = dir, ModelId = curModel };
                        continue;
                    }
                    var p = rePref.Match(line);
                    if (p.Success) curPref = int.Parse(p.Groups[1].Value);
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq);
                var val = line.Substring(eq + 1).Trim();

                if (curModel >= 0)
                {
                    if (!seen.Add(key)) continue; // primera ocurrencia
                    var e = models[curModel];
                    if (key == "Name") e.Name = val;
                    else if (key == "TargetPath") e.TargetPath = val;
                    else if (key == "Generator") { int g; if (int.TryParse(val, out g)) e.GenId = g; }
                }
                else if (curPref >= 0 && key == "Compiler" && !compilers.ContainsKey(curPref) && val.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    compilers[curPref] = val;
                }
            }

            var list = new List<EnvInfo>();
            foreach (var e in models.Values)
            {
                if (string.IsNullOrEmpty(e.TargetPath) || e.GenId == 0) continue;
                if (!Directory.Exists(e.TargetDir)) continue;
                string c;
                e.Compiler = compilers.TryGetValue(e.ModelId, out c) && File.Exists(c)
                    ? c
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v3.5\csc.exe");
                e.LastActivityUtc = new[]
                {
                    File.Exists(e.PerfFile) ? File.GetLastWriteTimeUtc(e.PerfFile) : DateTime.MinValue,
                    Directory.Exists(e.SpcDir) ? Directory.GetLastWriteTimeUtc(e.SpcDir) : DateTime.MinValue,
                    Directory.Exists(e.WebDir) ? Directory.GetLastWriteTimeUtc(e.WebDir) : DateTime.MinValue,
                }.Max();
                if (string.IsNullOrEmpty(e.Name)) e.Name = "Modelo " + e.ModelId;
                list.Add(e);
            }
            return list.OrderByDescending(e => e.LastActivityUtc).ToList();
        }
    }

    /// <summary>Una instalación de GeneXus que sirve para buildear por MSBuild.</summary>
    class GxInstall
    {
        public string Dir;
        public Version Ver;
        public string Targets => Path.Combine(Dir, "Genexus.Tasks.targets");
        public string GxNet => Path.Combine(Dir, "gxnet");
        public bool IsEv3 => Ver.Major == 10 && Ver.Minor == 3;
        public override string ToString() => $"{Path.GetFileName(Dir)}   ({Ver})";

        public static List<GxInstall> Detect()
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { @"SOFTWARE\WOW6432Node\Artech\Setup", @"SOFTWARE\Artech\Setup" })
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(root))
                    {
                        if (k == null) continue;
                        foreach (var sub in k.GetSubKeyNames())
                            using (var s = k.OpenSubKey(sub))
                            {
                                var d = s?.GetValue("InstallDir") as string;
                                if (!string.IsNullOrEmpty(d)) dirs.Add(d.TrimEnd('\\'));
                            }
                    }
                }
                catch { }
            }
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var b in new[] { Path.Combine(pf86, @"Artech\GeneXus"), Path.Combine(pf86, "GeneXus"), Path.Combine(pf, @"Artech\GeneXus"), Path.Combine(pf, "GeneXus"), @"C:\GeneXus" })
            {
                try { if (Directory.Exists(b)) foreach (var d in Directory.GetDirectories(b)) dirs.Add(d); } catch { }
            }
            foreach (var p in Process.GetProcessesByName("GeneXus"))
            {
                try { dirs.Add(Path.GetDirectoryName(p.MainModule.FileName)); } catch { }
            }

            var res = new List<GxInstall>();
            foreach (var d in dirs)
            {
                var g = TryCreate(d);
                if (g != null) res.Add(g);
            }
            return res.OrderByDescending(g => g.IsEv3).ThenByDescending(g => g.Ver).ToList();
        }

        public static GxInstall TryCreate(string dir)
        {
            try
            {
                var exe = Path.Combine(dir, "GeneXus.exe");
                if (!File.Exists(exe) || !File.Exists(Path.Combine(dir, "Genexus.Tasks.targets"))) return null;
                var fv = FileVersionInfo.GetVersionInfo(exe);
                var ver = new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart, fv.FilePrivatePart);
                if (ver.Major != 10) return null; // las KB de X Ev1..Ev3 son 10.x
                return new GxInstall { Dir = dir, Ver = ver };
            }
            catch { return null; }
        }
    }
}
