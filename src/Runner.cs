using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FastBuilder
{
    enum BuildMode { Mains, BuildAll, RebuildAll }

    class BuildPlan
    {
        public BuildMode Mode;
        public KbInfo Kb;
        public EnvInfo Env;
        public GxInstall Gx;
        public List<GxObj> Mains = new List<GxObj>();      // objetos a buildear (mains + sin main + cambiados sin destino)
        public List<GxObj> Directos = new List<GxObj>();   // web objects sin main con .rsp: se compilan con csc al final
        public List<KeyValuePair<string, string>> Verificar = new List<KeyValuePair<string, string>>(); // main → bld*.cs (gxexec al final)
        public List<GxObj> ChangedObjs = new List<GxObj>();
        public bool UseBuildOne;      // respaldo: un BuildOne de GeneXus por objeto
        public bool IsRepair;
        public bool Force;            // --forzar: respecificar aunque no haya cambios         // pasada automática que regenera objetos con referencias rotas
        public double EstimateSecs;   // estimación inicial total
        public int ExpectedSpec;      // objetos que se espera especificar (0 = no se sabe)
        public Func<int> CountOutdatedDlls; // se llama al empezar la compilación para estimar cuánto falta

        public int RealMains => Mains.Count(m => m.IsMain);

        /// <summary>Plan para "buildear lo cambiado": mains marcados + web objects sin main + cambiados que nadie compila.</summary>
        public static BuildPlan ForChanges(KbInfo kb, EnvInfo env, GxInstall gx, KbData data, IEnumerable<MainItem> targets, IEnumerable<ChangedItem> changed)
        {
            var p = new BuildPlan { Mode = BuildMode.Mains, Kb = kb, Env = env, Gx = gx };
            var keys = new HashSet<long>();
            foreach (var t in targets)
            {
                if (keys.Add(t.Obj.Key)) p.Mains.Add(t.Obj);
                if (t.Directo && data.HasOwnRsp(t.Obj)) p.Directos.Add(t.Obj);
            }
            foreach (var c in changed)
            {
                p.ChangedObjs.Add(c.Obj);
                if (keys.Add(c.Obj.Key)) p.Mains.Add(c.Obj); // solo lo marcado: los cambiados se especifican y generan ellos mismos (sin arrastrar el árbol de llamadas)
            }
            p.AddVerificar(data);
            p.EstimateSecs = Estimate(RunHistory.Defaults(RunHistory.Load(kb), BuildMode.Mains), p.RealMains, p.ChangedObjs, p.Directos.Count);
            return p;
        }

        public void AddVerificar(KbData data)
        {
            Verificar.Clear();
            foreach (var m in Mains.Where(m => m.IsMain))
                Verificar.Add(new KeyValuePair<string, string>(m.QualifiedName, data.BldFor(m)));
        }

        /// <summary>Segunda pasada: regenerar los objetos cuyo código generado referencia tipos que ya no existen.</summary>
        public static BuildPlan ForRepair(BuildPlan prev, KbData data, IEnumerable<string> files)
        {
            var objs = files.Select(f => data.ObjectForSource(f)).Where(o => o != null).Distinct().ToList();
            if (objs.Count == 0) return null;
            var p = new BuildPlan { Mode = BuildMode.Mains, Kb = prev.Kb, Env = prev.Env, Gx = prev.Gx, IsRepair = true, UseBuildOne = prev.UseBuildOne };
            p.Mains.AddRange(objs);
            p.ChangedObjs.AddRange(objs);
            p.AddVerificar(data);
            p.EstimateSecs = Estimate(RunHistory.Defaults(RunHistory.Load(p.Kb), BuildMode.Mains), p.RealMains, objs, 0);
            return p;
        }

        public static double Estimate(RunHistory.Rates r, int mains, IEnumerable<GxObj> changed, int directos)
        {
            double spec = changed.Sum(o => o.SpecSecs > 0 ? Math.Min(o.SpecSecs, 600) : r.SpecPerObj);
            return r.PreSecs + spec + r.GenTail + mains * (r.CompilePerMain + 2) + directos + 10;
        }

        public string Title
        {
            get
            {
                switch (Mode)
                {
                    case BuildMode.Mains:
                        var n = Mains.Count;
                        return $"Build de {n} objeto{(n == 1 ? "" : "s")} ({RealMains} main{(RealMains == 1 ? "" : "s")})";
                    case BuildMode.BuildAll: return "Build All";
                    default: return "Rebuild All";
                }
            }
        }
    }

    /// <summary>Las tareas MSBuild propias van dentro del .exe y se extraen la primera vez.</summary>
    static class TaskDlls
    {
        public static readonly string[] Names = { "FastBuilder.Init.dll", "FastBuilder.Tasks.dll" };

        public static string Ensure()
        {
            var asm = typeof(TaskDlls).Assembly;
            var blobs = new List<byte[]>();
            foreach (var n in Names)
                using (var s = asm.GetManifestResourceStream(n))
                {
                    if (s == null) return null;
                    var ms = new MemoryStream();
                    s.CopyTo(ms);
                    blobs.Add(ms.ToArray());
                }
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = BitConverter.ToString(sha.ComputeHash(blobs.SelectMany(b => b).ToArray())).Replace("-", "").Substring(0, 10);
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastBuilder", "tareas", hash);
            Directory.CreateDirectory(dir);
            for (int i = 0; i < Names.Length; i++)
            {
                var f = Path.Combine(dir, Names[i]);
                if (!File.Exists(f) || new FileInfo(f).Length != blobs[i].Length) File.WriteAllBytes(f, blobs[i]);
            }
            return dir;
        }
    }

    class SpecTime { public string Name; public double Secs; }

    class RunHistory
    {
        public DateTime When;
        public string Mode;
        public int SpecN, CompileDlls, MainsN;
        public double PreSecs, SpecSecs, CompileSecs, TotalSecs;
        public bool Ok;

        public static string FileFor(KbInfo kb) => Path.Combine(DataDir.For(kb.Name), "historial.csv");

        public static List<RunHistory> Load(KbInfo kb)
        {
            var l = new List<RunHistory>();
            var f = FileFor(kb);
            if (!File.Exists(f)) return l;
            foreach (var line in File.ReadAllLines(f).Skip(1))
            {
                var p = line.Split(';');
                if (p.Length < 11) continue;
                try
                {
                    l.Add(new RunHistory
                    {
                        When = DateTime.ParseExact(p[0], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                        Mode = p[1],
                        SpecN = int.Parse(p[2]), CompileDlls = int.Parse(p[3]), MainsN = int.Parse(p[4]),
                        PreSecs = double.Parse(p[5], CultureInfo.InvariantCulture),
                        SpecSecs = double.Parse(p[6], CultureInfo.InvariantCulture),
                        CompileSecs = double.Parse(p[7], CultureInfo.InvariantCulture),
                        TotalSecs = double.Parse(p[8], CultureInfo.InvariantCulture),
                        Ok = p[9] == "OK",
                        CompileMainsN = p.Length > 11 ? int.Parse(p[11]) : 0
                    });
                }
                catch { }
            }
            return l;
        }

        public int CompileMainsN;

        public void Append(KbInfo kb)
        {
            var f = FileFor(kb);
            if (!File.Exists(f)) File.WriteAllText(f, "fecha;modo;especificados;dll_compilados;objetos_pedidos;seg_previo;seg_especificacion;seg_compilacion;seg_total;resultado;version;mains_compilados\n");
            var ci = CultureInfo.InvariantCulture;
            File.AppendAllText(f, string.Join(";", When.ToString("yyyy-MM-dd HH:mm", ci), Mode, SpecN, CompileDlls, MainsN,
                PreSecs.ToString("0", ci), SpecSecs.ToString("0", ci), CompileSecs.ToString("0", ci), TotalSecs.ToString("0", ci), Ok ? "OK" : "ERROR", "1", CompileMainsN) + "\n");
        }

        public class Rates
        {
            public double PreSecs = 150, SpecPerObj = 2.0, CompilePerDll = 2.8, DllsPerSpec = 0.37, CompilePerMain = 15, GenTail = 60;
        }

        /// <summary>Promedios aprendidos de corridas anteriores del mismo tipo (con valores por defecto medidos en una KB real).</summary>
        public static Rates Defaults(List<RunHistory> h, BuildMode mode)
        {
            var r = new Rates();
            if (mode == BuildMode.Mains) r.PreSecs = 30;
            var ok = h.Where(x => x.Ok).OrderByDescending(x => x.When).ToList();
            var same = ok.Where(x => x.Mode == mode.ToString()).Take(10).ToList();
            if (same.Count > 0) r.PreSecs = same.Average(x => x.PreSecs);
            var sp = ok.Where(x => x.SpecN >= 20 && x.SpecSecs > 0).Take(10).ToList();
            if (sp.Count > 0) r.SpecPerObj = sp.Sum(x => x.SpecSecs) / sp.Sum(x => x.SpecN);
            var cp = ok.Where(x => x.CompileDlls >= 5 && x.CompileSecs > 0).Take(10).ToList();
            if (cp.Count > 0) r.CompilePerDll = cp.Sum(x => x.CompileSecs) / cp.Sum(x => x.CompileDlls);
            var mp = ok.Where(x => x.SpecN >= 50 && x.CompileDlls > 0 && x.Mode != "Mains").Take(10).ToList();
            if (mp.Count > 0) r.DllsPerSpec = (double)mp.Sum(x => x.CompileDlls) / mp.Sum(x => x.SpecN);
            var cm = ok.Where(x => x.CompileMainsN >= 2 && x.CompileSecs > 0 && x.Mode == "Mains").Take(10).ToList();
            if (cm.Count > 0) r.CompilePerMain = cm.Sum(x => x.CompileSecs) / cm.Sum(x => x.CompileMainsN);
            return r;
        }
    }

    class BuildRun
    {
        public readonly BuildPlan Plan;
        public DateTime Start;
        public DateTime? End;
        public int? ExitCode;
        public bool Cancelled;
        public string LogFile, ProjectFile;
        Process proc;
        StreamWriter log;
        readonly ConcurrentQueue<string> queue = new ConcurrentQueue<string>();

        // Estado que se muestra
        public string Phase = "Preparando";
        public string Detail = "";
        public int SpecI, SpecN, SpecLines;
        public string SpecCurrent;
        DateTime specCurrentStart;
        public int GenFiles;
        public readonly HashSet<string> GenObjs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public int CompileObjs, CompileFailed, CompileMains;
        public string CompileCurrent;
        public volatile int CompileDllEstimate;
        public int MainI, MainN, MainsDone;
        public string MainCurrent;
        public int Warnings, Errors;
        public readonly List<string> ErrorLines = new List<string>();
        public readonly List<SpecTime> SpecTimes = new List<SpecTime>();
        public readonly List<string> SectionsFailed = new List<string>();
        readonly List<DateTime> specStamps = new List<DateTime>();
        readonly List<double> mainDurations = new List<double>();
        DateTime mainStart;
        public DateTime? SpecStart, SpecEnd, CompileStart, CompileEnd, FirstWorkStart;
        bool inSummary;
        RunHistory.Rates rates = new RunHistory.Rates();
        public bool TaskLoadFailed;          // la tarea propia no cargó: hay que repetir con BuildOne por objeto
        // .cs con error CS0246 (tipo no encontrado): código generado viejo, p. ej. llama a un proc que cambió su propiedad Main
        public readonly HashSet<string> MissingTypeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Regex reMissingType = new Regex(@"^\s*([^\s(]+\.cs)\(\d+,\d+\):\s*error CS0246", RegexOptions.IgnoreCase);
        public int DirectI, DirectsDone, VerifyI;
        bool verifying;
        string tasksDir;
        bool SinglePass => Plan.Mode != BuildMode.Mains || !Plan.UseBuildOne;

        static readonly Regex reMarker = new Regex(@"^\s*@@GXB (\w+)\s*(.*)$");
        static readonly Regex reSection = new Regex(@"^\s*========== (.+?) (started|finished) ==========\s*$");
        static readonly Regex reSpec = new Regex(@"^\s*Specifying\s+(?:(BC|stub)\s+)?(\S+)(?:\s+\((\d+) of (\d+)\))?\s*\.\.\.", RegexOptions.IgnoreCase);
        static readonly Regex reLoading = new Regex(@"^\s*Loading objects to specify \.\.\.(\d+)", RegexOptions.IgnoreCase);
        static readonly Regex reGen = new Regex(@"^\s*Generating to (.+)$", RegexOptions.IgnoreCase);
        static readonly Regex reGxExec = new Regex(@"^\s*gxexec\s+""[^""]*\\bld([^""\\]+)\.cs""", RegexOptions.IgnoreCase);
        static readonly Regex reBuilding = new Regex(@"^\s*Building (bin\\\S+)", RegexOptions.IgnoreCase);
        static readonly Regex reCompiling = new Regex(@"^\s*Compiling (\S+?)\.\.\.(\w+)", RegexOptions.IgnoreCase);
        static readonly Regex reResult = new Regex(@"> (.+?) (Success|Failed)(?:\s*\[[^\]]*\])?\s*$", RegexOptions.IgnoreCase);
        static readonly Regex reCsErr = new Regex(@"\): error CS\d+", RegexOptions.IgnoreCase);
        static readonly Regex reMsbuildPrefix = new Regex(@"^\s*(?:.*?\.msbuild(?:\(\d+,\d+\))?|MSBUILD|EXEC)\s*:\s*(error|warning)(?:\s+[A-Z]+\d+)?\s*:\s*", RegexOptions.IgnoreCase);
        static readonly Regex reProjSuffix = new Regex(@"\s*\[[^\]]*\.msbuild\]\s*$", RegexOptions.IgnoreCase);

        public BuildRun(BuildPlan plan) { Plan = plan; }

        public bool Running => proc != null && !End.HasValue;
        public TimeSpan Elapsed => (End ?? DateTime.Now) - Start;

        public void Begin()
        {
            var hist = RunHistory.Load(Plan.Kb);
            rates = RunHistory.Defaults(hist, Plan.Mode);

            var dir = DataDir.For(Plan.Kb.Name);
            if (Plan.Mode == BuildMode.Mains && !Plan.UseBuildOne)
            {
                try { tasksDir = TaskDlls.Ensure(); } catch { tasksDir = null; }
                if (tasksDir == null) Plan.UseBuildOne = true;
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            ProjectFile = Path.Combine(dir, "logs", $"{stamp}_{Plan.Mode}.msbuild");
            LogFile = Path.Combine(dir, "logs", $"{stamp}_{Plan.Mode}.log");
            File.WriteAllText(ProjectFile, BuildProject(), Encoding.UTF8);
            log = new StreamWriter(LogFile, false, Encoding.UTF8) { AutoFlush = true };
            log.WriteLine($"# FastBuilder — {Plan.Title} — KB {Plan.Kb.Dir} — ambiente {Plan.Env.Name} — GeneXus {Plan.Gx.Dir}");

            var msbuild = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v4.0.30319\MSBuild.exe");
            var enc = ProcUtil.ConsoleEncoding();
            var psi = new ProcessStartInfo(msbuild, $"\"{ProjectFile}\" /nologo /v:n /p:FastBuilder=1")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Plan.Gx.Dir,
                StandardOutputEncoding = enc,
                StandardErrorEncoding = enc
            };
            // El IDE tiene gxnet en el PATH: sin esto la compilación (gxexec bld*.cs) falla
            psi.EnvironmentVariables["PATH"] = Plan.Gx.GxNet + ";" + Plan.Gx.Dir + ";" + (Environment.GetEnvironmentVariable("PATH") ?? "");

            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) queue.Enqueue(e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) queue.Enqueue(e.Data); };
            proc.Exited += (s, e) => queue.Enqueue("@@GXB __EXIT__");
            Start = DateTime.Now;
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
        }

        string BuildProject()
        {
            var sb = new StringBuilder();
            sb.AppendLine("<Project DefaultTargets=\"GXB\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">");
            sb.AppendLine($"  <Import Project=\"{ProcUtil.XmlEsc(Plan.Gx.Targets)}\"/>");
            bool varios = Plan.Mode == BuildMode.Mains && !Plan.UseBuildOne;
            if (varios)
            {
                sb.AppendLine($"  <UsingTask TaskName=\"FastBuilder.Tasks.FBInit\" AssemblyFile=\"{ProcUtil.XmlEsc(Path.Combine(tasksDir, TaskDlls.Names[0]))}\"/>");
                sb.AppendLine($"  <UsingTask TaskName=\"FastBuilder.Tasks.BuildVarios\" AssemblyFile=\"{ProcUtil.XmlEsc(Path.Combine(tasksDir, TaskDlls.Names[1]))}\"/>");
            }
            sb.AppendLine("  <Target Name=\"GXB\">");
            if (varios) sb.AppendLine($"    <FBInit GxDir=\"{ProcUtil.XmlEsc(Plan.Gx.Dir)}\"/>");
            sb.AppendLine($"    <OpenKnowledgeBase Directory=\"{ProcUtil.XmlEsc(Plan.Kb.Dir)}\"/>");
            sb.AppendLine($"    <SetActiveEnvironment EnvironmentName=\"{ProcUtil.XmlEsc(Plan.Env.Name)}\"/>");
            sb.AppendLine("    <Message Importance=\"high\" Text=\"@@GXB KBLISTA\"/>");
            if (varios)
            {
                // Un solo "Build with these only" con todos los objetos: una sola lista de cambios, una generación y una compilación
                var names = string.Join(";", Plan.Mains.Select(m => m.QualifiedName));
                sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB VARIOS {Plan.Mains.Count}\"/>");
                sb.AppendLine($"    <BuildVarios ObjectNames=\"{ProcUtil.XmlEsc(names)}\" BuildCalled=\"false\" ForceRebuild=\"{(Plan.Force ? "true" : "false")}\" ContinueOnError=\"ErrorAndContinue\"/>");
            }
            else if (Plan.Mode == BuildMode.Mains)
            {
                int i = 0;
                foreach (var m in Plan.Mains)
                {
                    i++;
                    var n = ProcUtil.XmlEsc(m.QualifiedName);
                    sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB MAIN {i}/{Plan.Mains.Count} {n}\"/>");
                    sb.AppendLine($"    <BuildOne ObjectName=\"{n}\" BuildCalled=\"false\" ForceRebuild=\"false\" ContinueOnError=\"ErrorAndContinue\"/>");
                    sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB MAINFIN {i}\"/>");
                }
            }
            if (varios && Plan.Verificar.Count > 0)
            {
                // Red de seguridad: el bld de cada main con gxexec (lo mismo que hace GeneXus al compilar).
                // Si GeneXus ya lo compiló no hace nada (compara fechas); si un paso previo cortó la compilación, la completa.
                var gxexec = Path.Combine(Plan.Gx.GxNet, "gxexec.exe");
                int i = 0;
                foreach (var kv in Plan.Verificar)
                {
                    i++;
                    var bldPath = Path.Combine(Plan.Env.WebDir, kv.Value);
                    sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB VERIFICA {i}/{Plan.Verificar.Count} {ProcUtil.XmlEsc(kv.Key)}\"/>");
                    var cmd = $"\"{gxexec}\" \"{bldPath}\" -r:GxBaseBuilder.dll -arg:csc=\"{Plan.Env.Compiler}\"";
                    sb.AppendLine($"    <Exec Command=\"{ProcUtil.XmlEsc(cmd)}\" WorkingDirectory=\"{ProcUtil.XmlEsc(Plan.Env.WebDir)}\" Condition=\"Exists('{ProcUtil.XmlEsc(bldPath)}')\" ContinueOnError=\"ErrorAndContinue\"/>");
                }
            }
            if (Plan.Mode == BuildMode.Mains && Plan.Directos.Count > 0)
            {
                // Web objects sin main: se compila su dll con el .rsp que dejó GeneXus (lo mismo que haría el bld de un main)
                int i = 0;
                foreach (var d in Plan.Directos)
                {
                    i++;
                    sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB DIRECTO {i}/{Plan.Directos.Count} {ProcUtil.XmlEsc(d.QualifiedName)}\"/>");
                    var cmd = $"\"{Plan.Env.Compiler}\" /nologo @{d.OwnRsp}.rsp";
                    sb.AppendLine($"    <Exec Command=\"{ProcUtil.XmlEsc(cmd)}\" WorkingDirectory=\"{ProcUtil.XmlEsc(Plan.Env.WebDir)}\" ContinueOnError=\"ErrorAndContinue\"/>");
                    sb.AppendLine($"    <Message Importance=\"high\" Text=\"@@GXB DIRECTOFIN {i} {ProcUtil.XmlEsc(d.OwnRsp)}\"/>");
                }
            }
            if (Plan.Mode != BuildMode.Mains)
            {
                var force = Plan.Mode == BuildMode.RebuildAll ? "true" : "false";
                sb.AppendLine($"    <BuildAll ForceRebuild=\"{force}\" ContinueOnError=\"ErrorAndContinue\"/>");
            }
            sb.AppendLine("    <Message Importance=\"high\" Text=\"@@GXB CERRANDO\"/>");
            sb.AppendLine("    <CloseKnowledgeBase/>");
            sb.AppendLine("  </Target>");
            sb.AppendLine("</Project>");
            return sb.ToString();
        }

        public void Cancel()
        {
            if (!Running) return;
            Cancelled = true;
            ProcUtil.KillTree(proc.Id);
        }

        /// <summary>Procesa las líneas recibidas; devuelve las que hay que mostrar en el log.</summary>
        public List<string> Drain(out bool finished)
        {
            finished = false;
            var shown = new List<string>();
            string line;
            while (queue.TryDequeue(out line))
            {
                if (line == "@@GXB __EXIT__")
                {
                    finished = Finish();
                    continue;
                }
                var now = DateTime.Now;
                log?.WriteLine($"{(now - Start).TotalSeconds,8:0.0} {line}");
                if (Parse(line, now)) shown.Add(line);
            }
            return shown;
        }

        bool Finish()
        {
            if (End.HasValue) return false;
            // Puede haber líneas todavía en la cola
            string line;
            while (queue.TryDequeue(out line)) { log?.WriteLine(line); Parse(line, DateTime.Now); }
            End = DateTime.Now;
            try { proc.WaitForExit(5000); ExitCode = proc.ExitCode; } catch { }
            CloseSpec(End.Value);
            if (CompileStart.HasValue && !CompileEnd.HasValue) CompileEnd = End;
            Phase = Cancelled ? "Cancelado"
                  : TaskLoadFailed ? "La tarea de build en una pasada no cargó"
                  : (ExitCode == 0 && Errors == 0 ? "Terminado" : "Terminado con errores");
            try
            {
                new RunHistory
                {
                    When = Start,
                    Mode = Plan.Mode.ToString(),
                    SpecN = Math.Max(SpecN, SpecLines),
                    CompileDlls = CompileObjs,
                    CompileMainsN = CompileMains,
                    MainsN = Plan.Mains.Count,
                    PreSecs = ((SpecStart ?? FirstWorkStart ?? End.Value) - Start).TotalSeconds,
                    SpecSecs = SpecStart.HasValue ? ((SpecEnd ?? End.Value) - SpecStart.Value).TotalSeconds : 0,
                    CompileSecs = CompileStart.HasValue ? ((CompileEnd ?? End.Value) - CompileStart.Value).TotalSeconds : 0,
                    TotalSecs = (End.Value - Start).TotalSeconds,
                    Ok = !Cancelled && ExitCode == 0 && Errors == 0
                }.Append(Plan.Kb);
            }
            catch { }
            try { File.WriteAllText(Path.ChangeExtension(LogFile, ".resumen.txt"), Summary(), Encoding.UTF8); } catch { }
            log?.Dispose();
            log = null;
            return true;
        }

        void CloseSpec(DateTime now)
        {
            if (SpecCurrent != null)
            {
                SpecTimes.Add(new SpecTime { Name = SpecCurrent, Secs = (now - specCurrentStart).TotalSeconds });
                SpecCurrent = null;
            }
        }

        bool Parse(string line, DateTime now)
        {
            if (line.Trim().Length == 0) return false;
            var t = line.Trim();
            if (t == "Build succeeded." || t == "Build FAILED.") inSummary = true;

            var mk = reMarker.Match(line);
            if (mk.Success)
            {
                var arg = mk.Groups[2].Value;
                switch (mk.Groups[1].Value)
                {
                    case "KBLISTA": Phase = "KB abierta"; break;
                    case "MAIN":
                        var sl = arg.IndexOf(' ');
                        var nums = sl > 0 ? arg.Substring(0, sl).Split('/') : new[] { "0", "0" };
                        int.TryParse(nums[0], out MainI);
                        int.TryParse(nums[1], out MainN);
                        MainCurrent = sl > 0 ? arg.Substring(sl + 1) : arg;
                        mainStart = now;
                        if (!FirstWorkStart.HasValue) FirstWorkStart = now;
                        SpecI = SpecN = 0;
                        break;
                    case "MAINFIN":
                        MainsDone++;
                        CloseSpec(now);
                        mainDurations.Add((now - mainStart).TotalSeconds);
                        break;
                    case "VARIOS":
                        Phase = "Calculando qué buildear";
                        if (!FirstWorkStart.HasValue) FirstWorkStart = now;
                        break;
                    case "VERIFICA":
                        verifying = true;
                        var sp3 = arg.IndexOf(' ');
                        int.TryParse((sp3 > 0 ? arg.Substring(0, sp3) : arg).Split('/')[0], out VerifyI);
                        Phase = "Verificando compilación de mains";
                        CompileCurrent = sp3 > 0 ? arg.Substring(sp3 + 1) : arg;
                        if (!SpecEnd.HasValue && SpecStart.HasValue) SpecEnd = now;
                        MarkCompileStart(now);
                        break;
                    case "DIRECTO":
                        var sp2 = arg.IndexOf(' ');
                        int.TryParse((sp2 > 0 ? arg.Substring(0, sp2) : arg).Split('/')[0], out DirectI);
                        Phase = "Compilando objetos sin main";
                        CompileCurrent = sp2 > 0 ? arg.Substring(sp2 + 1) : arg;
                        MarkCompileStart(now);
                        break;
                    case "DIRECTOFIN":
                        DirectsDone++;
                        CompileObjs++;
                        var rsp = arg.IndexOf(' ') > 0 ? arg.Substring(arg.IndexOf(' ') + 1) : "";
                        var dll = Path.Combine(Plan.Env.WebDir, "bin", rsp + ".dll");
                        if (rsp.Length > 0 && File.Exists(dll) && File.GetLastWriteTime(dll) < now.AddMinutes(-2))
                        {
                            CompileFailed++;
                            AddError($"No se compiló {CompileCurrent} (bin\\{rsp}.dll no cambió): agregalo a un main como MegaCompilador.");
                        }
                        break;
                    case "CERRANDO": Phase = "Cerrando la KB"; CloseSpec(now); if (CompileStart.HasValue && !CompileEnd.HasValue) CompileEnd = now; break;
                }
                return false;
            }

            if ((t.Contains("MSB4062") || t.Contains("MSB4036") || t.Contains("MSB4018") || t.Contains("MSB4061")) &&
                (t.Contains("BuildVarios") || t.Contains("FBInit")))
                TaskLoadFailed = true;

            var sec = reSection.Match(line);
            if (sec.Success)
            {
                var name = sec.Groups[1].Value;
                bool started = sec.Groups[2].Value == "started";
                if (started)
                {
                    Phase = Translate(name);
                    if (name == "Specification") { if (!SpecStart.HasValue) SpecStart = now; }
                    else if (name == "Compilation") { MarkCompileStart(now); CloseSpec(now); if (!SpecEnd.HasValue && SpecStart.HasValue) SpecEnd = now; }
                    else if (name.Contains(" Compilation for "))
                    {
                        CompileCurrent = name.Substring(0, name.IndexOf(" Compilation for ", StringComparison.Ordinal));
                        Phase = "Compilando";
                        MarkCompileStart(now);
                    }
                    if (!FirstWorkStart.HasValue && name.StartsWith("Pattern generation")) FirstWorkStart = now;
                }
                else if (name == "Specification" && !SpecEnd.HasValue) { SpecEnd = now; CloseSpec(now); }
                return true;
            }

            var sp = reSpec.Match(line);
            if (sp.Success)
            {
                if (!SpecStart.HasValue) SpecStart = now;
                if (sp.Groups[3].Success)
                {
                    CloseSpec(now);
                    SpecCurrent = sp.Groups[2].Value;
                    specCurrentStart = now;
                    SpecI = int.Parse(sp.Groups[3].Value);
                    SpecN = int.Parse(sp.Groups[4].Value);
                    SpecLines++;
                    specStamps.Add(now);
                    Phase = "Especificando";
                }
                return true;
            }

            var ld = reLoading.Match(line);
            if (ld.Success) { Phase = "Cargando objetos a especificar"; Detail = ld.Groups[1].Value; return false; }
            if (t.StartsWith("Building changed objects list", StringComparison.OrdinalIgnoreCase)) { Phase = "Calculando qué buildear"; return true; }

            var gm = reGen.Match(line);
            if (gm.Success)
            {
                GenFiles++;
                var f = gm.Groups[1].Value.Trim();
                if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) GenObjs.Add(Path.GetFileNameWithoutExtension(f));
                return false;
            }

            var gx = reGxExec.Match(line);
            if (gx.Success && !verifying)
            {
                CompileMains++;
                CompileCurrent = gx.Groups[1].Value;
                MarkCompileStart(now);
                return true;
            }
            if (reBuilding.IsMatch(line)) { CompileObjs++; return true; }
            var cm = reCompiling.Match(line);
            if (cm.Success)
            {
                CompileObjs++;
                if (!string.Equals(cm.Groups[2].Value, "success", StringComparison.OrdinalIgnoreCase))
                {
                    CompileFailed++;
                    AddError($"No compiló {cm.Groups[1].Value}");
                }
                return false;
            }

            var rs = reResult.Match(line);
            if (rs.Success && rs.Groups[2].Value.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            {
                SectionsFailed.Add(rs.Groups[1].Value);
            }

            if (!inSummary)
            {
                var pre = reMsbuildPrefix.Match(line);
                if (pre.Success)
                {
                    var msg = reProjSuffix.Replace(line.Substring(pre.Length), "").Trim();
                    if (pre.Groups[1].Value.Equals("warning", StringComparison.OrdinalIgnoreCase)) { Warnings++; return false; }
                    Errors++;
                    AddError(msg);
                    return true;
                }
                var mt = reMissingType.Match(line);
                if (mt.Success) MissingTypeFiles.Add(mt.Groups[1].Value);
                if (reCsErr.IsMatch(line)) { Errors++; AddError(reProjSuffix.Replace(t, "")); return true; }
            }
            return !inSummary || t.StartsWith("Time Elapsed");
        }

        void MarkCompileStart(DateTime now)
        {
            if (CompileStart.HasValue) return;
            CompileStart = now;
            var f = Plan.CountOutdatedDlls;
            if (f != null && Plan.Mode != BuildMode.Mains)
                System.Threading.Tasks.Task.Run(() => { try { CompileDllEstimate = f(); } catch { } });
        }

        void AddError(string msg)
        {
            if (ErrorLines.Count < 500 && !ErrorLines.Contains(msg)) ErrorLines.Add(msg);
        }

        static string Translate(string s)
        {
            if (s == "Open Knowledge Base Task") return "Abriendo la KB";
            if (s == "Close Knowledge Base Task") return "Cerrando la KB";
            if (s.StartsWith("Pattern generation")) return "Aplicando patrones " + s.Substring("Pattern generation".Length).Trim();
            if (s == "Specification") return "Especificando";
            if (s.EndsWith("Generation")) return "Generando";
            if (s == "Compilation") return "Compilando";
            if (s == "Web config update") return "Actualizando web.config";
            if (s.StartsWith("Export roles to GAM")) return "Exportando roles a GAM";
            if (s.StartsWith("GAM Applications Registration")) return "Registrando aplicaciones GAM";
            if (s.StartsWith("Integrated Security")) return "Inicializando seguridad integrada";
            if (s.IndexOf("Reorg", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Impact", StringComparison.OrdinalIgnoreCase) >= 0) return "Reorganización / impacto";
            if (s == "Build One Task" || s == "Build All Task") return "Buildeando";
            return s;
        }

        // ------------------------------------------------------------------ estimación

        public class Eta
        {
            public double Fraction;          // 0..1
            public TimeSpan? Remaining;
            public string Progress = "";      // "35 de 67 objetos"
        }

        double SpecRateSecs()
        {
            // segundos por objeto, medidos sobre los últimos objetos (rendimiento real con los daemons en paralelo)
            int n = specStamps.Count;
            if (n >= 6)
            {
                int k = Math.Min(n - 1, 40);
                var secs = (specStamps[n - 1] - specStamps[n - 1 - k]).TotalSeconds / k;
                var cur = SpecCurrent != null ? (DateTime.Now - specCurrentStart).TotalSeconds : 0;
                return Math.Max(secs, cur / Math.Max(1, k / 4.0));
            }
            return rates.SpecPerObj;
        }

        public Eta Estimate()
        {
            var e = new Eta();
            var el = Elapsed.TotalSeconds;
            if (End.HasValue) { e.Fraction = 1; e.Remaining = TimeSpan.Zero; e.Progress = "Terminado"; return e; }

            if (Plan.Mode == BuildMode.Mains && !Plan.UseBuildOne)
            {
                // Una pasada: lista de cambios → especificación (i de n) → cola de generación (~1 min fijo) → un bld por main → sin main
                int mainsTotal = Math.Max(Plan.RealMains, CompileMains);
                double perMain = CompileStart.HasValue && CompileMains >= 2
                    ? ((CompileEnd ?? DateTime.Now) - CompileStart.Value).TotalSeconds / CompileMains
                    : rates.CompilePerMain;
                double tail = Math.Max(0, Plan.Directos.Count - DirectsDone) * 1.0 + 10; // sin main + web.config / GAM
                double rem;
                if (!SpecStart.HasValue && !CompileStart.HasValue)
                {
                    int expected = Math.Max(1, Plan.ChangedObjs.Count);
                    rem = Math.Max(5, rates.PreSecs - el) + expected * rates.SpecPerObj + rates.GenTail + mainsTotal * perMain + tail;
                    e.Progress = Phase == "Generando" ? "generando (nada para especificar)" : "calculando qué especificar";
                }
                else if (!CompileStart.HasValue)
                {
                    double sRem = SpecN > 0 ? Math.Max(0, SpecN - SpecI) * SpecRateSecs() : rates.SpecPerObj;
                    double genRem = SpecEnd.HasValue ? Math.Max(5, rates.GenTail - (DateTime.Now - SpecEnd.Value).TotalSeconds) : rates.GenTail;
                    rem = (SpecEnd.HasValue ? 0 : sRem) + genRem + mainsTotal * perMain + tail;
                    e.Progress = SpecEnd.HasValue ? "generando" : SpecN > 0 ? $"especificados {SpecI} de {SpecN}" : "especificando";
                }
                else if (verifying || DirectI > 0)
                {
                    rem = Math.Max(0, Plan.Verificar.Count - VerifyI + 1) * 3.0 + tail;
                    e.Progress = $"verificando {VerifyI} de {Plan.Verificar.Count} mains" + (Plan.Directos.Count > 0 ? $" · sin main {DirectsDone} de {Plan.Directos.Count}" : "");
                }
                else
                {
                    rem = Math.Max(0, mainsTotal - CompileMains) * perMain + Plan.Verificar.Count * 2.0 + tail;
                    e.Progress = $"compilados {CompileMains} de {mainsTotal} mains" + (Plan.Directos.Count > 0 ? $" · sin main {DirectsDone} de {Plan.Directos.Count}" : "");
                }
                e.Remaining = TimeSpan.FromSeconds(rem);
                e.Fraction = Math.Min(0.99, el / (el + rem));
                return e;
            }

            if (Plan.Mode == BuildMode.Mains)
            {
                int n = Math.Max(1, MainN > 0 ? MainN : Plan.Mains.Count);
                double partial = 0;
                if (MainI > MainsDone)
                {
                    if (CompileCurrent != null && Phase == "Compilando") partial = 0.85;
                    else if (SpecN > 0) partial = 0.1 + 0.6 * SpecI / SpecN;
                    else if (Phase == "Generando") partial = 0.75;
                    else partial = 0.05;
                }
                e.Fraction = Math.Min(0.99, (MainsDone + partial) / n);
                e.Progress = MainI > 0 ? $"main {Math.Max(MainI, 1)} de {n}" + (SpecN > 0 && MainI > MainsDone ? $" · especificando {SpecI}/{SpecN}" : "") : "preparando";
                double initialRemaining = Plan.EstimateSecs - el;
                if (MainsDone > 0)
                {
                    double avg = mainDurations.Skip(mainDurations.Count > 2 ? 1 : 0).DefaultIfEmpty(mainDurations[0]).Average();
                    double measured = (n - MainsDone - partial) * avg;
                    double w = Math.Min(1.0, MainsDone / 3.0);
                    e.Remaining = TimeSpan.FromSeconds(Math.Max(0, w * measured + (1 - w) * Math.Max(initialRemaining, measured * 0.5)));
                }
                else
                    e.Remaining = TimeSpan.FromSeconds(Math.Max(initialRemaining, 30));
                return e;
            }

            // Build All / Rebuild All: especificación (i de n) + cola de generación + compilación (dll pendientes)
            double perDll = rates.CompilePerDll;
            if (CompileStart.HasValue && CompileObjs >= 5)
                perDll = ((CompileEnd ?? DateTime.Now) - CompileStart.Value).TotalSeconds / CompileObjs;

            if (!SpecStart.HasValue && !CompileStart.HasValue)
            {
                double expected = Plan.ExpectedSpec > 0 ? Plan.ExpectedSpec : 0;
                double rem = Math.Max(10, rates.PreSecs - el);
                if (expected > 0) rem += expected * rates.SpecPerObj + expected * rates.DllsPerSpec * perDll;
                e.Remaining = expected > 0 || Plan.EstimateSecs > 0 ? TimeSpan.FromSeconds(Math.Max(rem, Plan.EstimateSecs - el)) : (TimeSpan?)null;
                e.Fraction = e.Remaining.HasValue ? el / (el + e.Remaining.Value.TotalSeconds) : 0.02;
                e.Progress = "preparando (patrones, objetos a buildear)";
                return e;
            }

            int specN = Math.Max(SpecN, Plan.ExpectedSpec);
            int dllEst = CompileDllEstimate > 0 ? Math.Max(CompileDllEstimate, CompileObjs) : (int)Math.Round(Math.Max(SpecN, SpecLines) * rates.DllsPerSpec);
            double specRem = 0, compileRem;
            if (!CompileStart.HasValue)
            {
                specRem = Math.Max(0, specN - SpecI) * SpecRateSecs();
                specRem += 30; // cola de generación
                compileRem = dllEst * perDll;
                e.Progress = specN > 0 ? $"especificados {SpecI} de {specN}" : "especificando";
            }
            else
            {
                compileRem = Math.Max(0, dllEst - CompileObjs) * perDll;
                e.Progress = $"compilados {CompileObjs} dll" + (dllEst > 0 ? $" de ~{dllEst}" : "") + $" ({CompileMains} mains)";
            }
            var remaining = specRem + compileRem + 15;
            e.Remaining = TimeSpan.FromSeconds(remaining);
            e.Fraction = Math.Min(0.99, el / (el + remaining));
            return e;
        }

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Plan.Title} — KB {Plan.Kb.Name} — ambiente {Plan.Env.Name}");
            sb.AppendLine($"Inicio {Start:dd/MM HH:mm:ss} · fin {(End ?? DateTime.Now):HH:mm:ss} · duración {Fmt.Dur(Elapsed)}");
            sb.AppendLine($"Resultado: {Phase}" + (ExitCode.HasValue ? $" (MSBuild terminó con código {ExitCode})" : ""));
            sb.AppendLine();
            if (SpecStart.HasValue) sb.AppendLine($"Antes de especificar (abrir KB, patrones, cálculo): {Fmt.Dur((SpecStart.Value - Start))}");
            if (SpecStart.HasValue) sb.AppendLine($"Especificación: {Math.Max(SpecLines, SpecI)} objetos en {Fmt.Dur(((SpecEnd ?? End ?? DateTime.Now) - SpecStart.Value))}");
            sb.AppendLine($"Generación: {Fmt.Num(GenObjs.Count)} objetos ({Fmt.Num(GenFiles)} archivos)");
            if (CompileStart.HasValue) sb.AppendLine($"Compilación: {CompileObjs} dll en {Fmt.Dur(((CompileEnd ?? End ?? DateTime.Now) - CompileStart.Value))} ({CompileMains} mains compilados por GeneXus)");
            if (Plan.Mode == BuildMode.Mains && Plan.UseBuildOne) sb.AppendLine($"Objetos buildeados (BuildOne): {MainsDone} de {Plan.Mains.Count}");
            if (Plan.Mode == BuildMode.Mains && !Plan.UseBuildOne)
            {
                sb.AppendLine($"Objetos pedidos: {Plan.Mains.Count} ({Plan.RealMains} mains) en una sola pasada");
                if (Plan.Verificar.Count > 0) sb.AppendLine($"Mains verificados con gxexec: {VerifyI} de {Plan.Verificar.Count}");
                if (Plan.Directos.Count > 0) sb.AppendLine($"Sin main compilados directo (.rsp): {DirectsDone} de {Plan.Directos.Count}");
            }
            sb.AppendLine($"Warnings: {Warnings} · Errores: {Errors}");
            var slow = SpecTimes.OrderByDescending(s => s.Secs).Take(8).ToList();
            if (slow.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Objetos que más tardaron en especificar (aprox.):");
                foreach (var s in slow) sb.AppendLine($"  {s.Name}: {Fmt.Dur(s.Secs)}");
            }
            if (SectionsFailed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Pasos que fallaron: " + string.Join(", ", SectionsFailed.Distinct()));
            }
            if (ErrorLines.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Errores:");
                foreach (var er in ErrorLines.Take(30)) sb.AppendLine("  " + er);
            }
            sb.AppendLine();
            sb.AppendLine("Log completo: " + LogFile);
            return sb.ToString();
        }
    }
}
