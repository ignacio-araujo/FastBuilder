using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("FastBuilder")]
[assembly: System.Reflection.AssemblyDescription("Build de GeneXus X Ev3 sin IDE: solo lo modificado, con avance y tiempo restante")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace FastBuilder
{
    static class Program
    {
        public static string StartKb;

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        [STAThread]
        static int Main(string[] args)
        {
            var a = ParseArgs(args);
            string v;
            if (a.ContainsKey("analizar") || a.ContainsKey("build"))
            {
                AttachConsole(-1);
                try { return Cli(a); }
                catch (Exception ex) { Out(a, "ERROR: " + ex.Message); return 2; }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (a.TryGetValue("kb", out v)) StartKb = v;
            else if (args.Length == 1 && Directory.Exists(args[0])) StartKb = args[0];
            Application.ThreadException += (s, e) => MessageBox.Show(e.Exception.ToString(), "FastBuilder — error inesperado");
            Application.Run(new MainForm());
            return 0;
        }

        static Dictionary<string, string> ParseArgs(string[] args)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
            {
                var s = args[i];
                if (!s.StartsWith("--") && !s.StartsWith("/")) continue;
                s = s.TrimStart('-', '/');
                string val = "";
                int c = s.IndexOfAny(new[] { ':', '=' });
                if (c > 0) { val = s.Substring(c + 1); s = s.Substring(0, c); }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--") && !args[i + 1].StartsWith("/")) val = args[++i];
                d[s] = val;
            }
            return d;
        }

        static StreamWriter outFile;

        static void Out(Dictionary<string, string> a, string s)
        {
            Console.WriteLine(s);
            string f;
            if (outFile == null && a.TryGetValue("salida", out f) && f.Length > 0) outFile = new StreamWriter(f, false, Encoding.UTF8) { AutoFlush = true };
            outFile?.WriteLine(s);
        }

        /// <summary>
        /// FastBuilder.exe --analizar --kb C:\Models\MiKB [--ambiente "Nombre"] [--salida archivo.txt]
        /// FastBuilder.exe --build mains|all|rebuild --kb C:\Models\MiKB [--mains auto|A,B,C] [--gx carpeta] [--salida archivo.txt]
        /// </summary>
        static int Cli(Dictionary<string, string> a)
        {
            string kbDir;
            if (!a.TryGetValue("kb", out kbDir) || kbDir.Length == 0) throw new Exception("Falta --kb <carpeta de la KB>");
            var kb = KbInfo.Load(kbDir);
            string envName;
            var env = a.TryGetValue("ambiente", out envName) && envName.Length > 0 ? kb.Envs.FirstOrDefault(e => e.Name.Equals(envName, StringComparison.OrdinalIgnoreCase)) : kb.GuessActiveEnv();
            if (env == null) throw new Exception("No encontré el ambiente " + envName + ". Hay: " + string.Join(", ", kb.Envs.Select(e => e.Name)));
            Out(a, $"KB {kb.Dir} · base {kb.DbName} en {kb.SqlServer} · ambiente {env.Name} (modelo {env.ModelId}) → {env.WebDir}");

            var t0 = DateTime.Now;
            var data = KbData.Load(kb, env, s => { });
            // --desde <días> (por defecto 7) o --desde todo: los pendientes más viejos no se listan
            string desde;
            double dias = 7;
            if (a.TryGetValue("desde", out desde) && desde.Length > 0)
                dias = desde.Equals("todo", StringComparison.OrdinalIgnoreCase) ? 0 : double.Parse(desde, System.Globalization.CultureInfo.InvariantCulture);
            var an = data.Analyze(null, dias > 0 ? DateTime.UtcNow.AddDays(-dias) : (DateTime?)null);
            Out(a, $"Leído en {Fmt.Dur(DateTime.Now - t0)}: {data.Objs.Values.Count(o => o.IsProgram)} objetos, {data.Objs.Values.Count(o => o.IsMain)} mains, {data.RspCount} dll indexados, modelo de diseño {data.DesignModel}, último build {Fmt.Local(data.LastBuildUtc)}");

            string mode;
            if (a.ContainsKey("analizar") || !a.TryGetValue("build", out mode))
            {
                Out(a, "");
                Out(a, $"Objetos modificados sin buildear ({(dias > 0 ? $"últimos {dias:0.#} días" : "todo lo pendiente")}): {an.Changed.Count}" +
                       (an.HiddenOlder > 0 ? $" · {an.HiddenOlder} más viejos ocultos (--desde todo para verlos)" : ""));
                foreach (var c in an.Changed)
                    Out(a, $"  {c.Obj.QualifiedName,-45} {c.Obj.TypeName,-14} {c.Motivo,-28} cambiado {Fmt.Local(c.Obj.LastChangeUtc),-12} especificado {Fmt.Local(c.Obj.SpecUtc),-12} → " +
                           (c.Destinos == 0 ? "NADIE LO COMPILA" : $"{c.Mains.Count} mains" + (c.SinMain.Count > 0 ? $" + {c.SinMain.Count} sin main" : "")));
                Out(a, "");
                Out(a, $"A buildear: {an.Mains.Count}");
                foreach (var m in an.Mains)
                    Out(a, $"  {m.Obj.QualifiedName,-45} {m.TipoTexto,-24} {(m.Directo ? (data.HasOwnRsp(m.Obj) ? "compila directo (" + m.Obj.OwnRsp + ".rsp)" : "SIN .rsp: MegaCompilador") : ""),-34} por {m.PorTexto}");
                foreach (var n in an.Notes) Out(a, "NOTA: " + n);
                string extra;
                if (a.TryGetValue("objeto", out extra) && extra.Length > 0)
                    foreach (var o in data.Find(extra))
                    {
                        var sm = new List<GxObj>();
                        var ms = data.MainsFor(o, sm);
                        Out(a, $"\n{o.QualifiedName} ({o.TypeName}{(o.IsMain ? ", main" : "")}, rsp propio: {o.OwnRsp ?? "no"}): lo compilan {ms.Count} mains: " +
                               string.Join(", ", ms.Select(m => m.QualifiedName).OrderBy(s => s).Take(60)) + (ms.Count > 60 ? " …" : "") +
                               (sm.Count > 0 ? $"\n  sin main en el camino: {string.Join(", ", sm.Select(w => w.QualifiedName))}" : ""));
                    }
                return 0;
            }

            string gxDir;
            var gx = a.TryGetValue("gx", out gxDir) && gxDir.Length > 0 ? GxInstall.TryCreate(gxDir) : GxInstall.Detect().FirstOrDefault(g => g.IsEv3);
            if (gx == null) throw new Exception("No encontré GeneXus X Ev3; indicá --gx <carpeta>");
            BuildPlan plan;
            switch (mode.ToLowerInvariant())
            {
                case "all":
                    plan = new BuildPlan { Kb = kb, Env = env, Gx = gx, Mode = BuildMode.BuildAll, CountOutdatedDlls = data.CountOutdatedDlls };
                    break;
                case "rebuild":
                    plan = new BuildPlan { Kb = kb, Env = env, Gx = gx, Mode = BuildMode.RebuildAll, ExpectedSpec = data.Objs.Values.Count(o => o.IsProgram), CountOutdatedDlls = data.CountOutdatedDlls };
                    break;
                default:
                    string list;
                    if (!a.TryGetValue("mains", out list) || list.Length == 0 || list.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        plan = BuildPlan.ForChanges(kb, env, gx, data, an.Mains, an.Changed);
                    else
                    {
                        plan = new BuildPlan { Kb = kb, Env = env, Gx = gx, Mode = BuildMode.Mains };
                        foreach (var n in list.Split(',', ';').Select(s => s.Trim()).Where(s => s.Length > 0))
                        {
                            var f = data.Find(n).ToList();
                            if (f.Count != 1) throw new Exception($"«{n}»: {(f.Count == 0 ? "no existe" : "es ambiguo, usá Modulo.Objeto")}");
                            plan.Mains.Add(f[0]);
                            if (!f[0].IsMain && f[0].IsWebObject && data.HasOwnRsp(f[0])) plan.Directos.Add(f[0]);
                        }
                        plan.ChangedObjs.AddRange(plan.Mains);
                        plan.AddVerificar(data);
                        plan.EstimateSecs = BuildPlan.Estimate(RunHistory.Defaults(RunHistory.Load(kb), BuildMode.Mains), plan.RealMains, plan.Mains, 0);
                    }
                    if (a.ContainsKey("buildone")) plan.UseBuildOne = true;
                    if (a.ContainsKey("forzar")) plan.Force = true;
                    if (plan.Mains.Count == 0) { Out(a, "No hay nada para buildear."); return 0; }
                    break;
            }
            Out(a, $"{plan.Title} con {gx.Dir}" + (plan.Mode == BuildMode.Mains ? ": " + string.Join(", ", plan.Mains.Select(m => m.QualifiedName)) + $" · estimado {Fmt.Dur(plan.EstimateSecs)}" : ""));

            var run = RunCli(a, plan);
            if (run.TaskLoadFailed && !run.Cancelled && plan.Mode == BuildMode.Mains && !plan.UseBuildOne)
            {
                Out(a, "La tarea de una pasada no cargó con este GeneXus: repito con un BuildOne por objeto.");
                plan.UseBuildOne = true;
                run = RunCli(a, plan);
            }
            if (!run.Cancelled && run.MissingTypeFiles.Count > 0)
            {
                var rep = BuildPlan.ForRepair(plan, data, run.MissingTypeFiles);
                if (rep != null) { Out(a, "Referencias rotas en código viejo: regenero " + string.Join(", ", rep.Mains.Select(o => o.QualifiedName))); run = RunCli(a, rep); }
            }
            outFile?.Dispose();
            return run.Cancelled ? 3 : run.ExitCode == 0 && run.Errors == 0 ? 0 : 1;
        }

        static BuildRun RunCli(Dictionary<string, string> a, BuildPlan plan)
        {
            var run = new BuildRun(plan);
            using (var mon = new ResourceMonitor(plan.Kb.SqlServer))
            {
                run.Begin();
                mon.TrackFrom(run.Start);
                Out(a, "Log: " + run.LogFile);
                var last = DateTime.MinValue;
                ConsoleCancelEventHandler h = (s, e) => { e.Cancel = true; run.Cancel(); };
                Console.CancelKeyPress += h;
                while (true)
                {
                    bool fin;
                    run.Drain(out fin);
                    if (fin) break;
                    if ((DateTime.Now - last).TotalSeconds >= 5)
                    {
                        last = DateTime.Now;
                        var eta = run.Estimate();
                        Out(a, $"[{Fmt.Clock(run.Elapsed)}] {eta.Fraction * 100,3:0}% {run.Phase,-26} {eta.Progress,-40} restante {(eta.Remaining.HasValue ? Fmt.Dur(eta.Remaining.Value) : "?"),-14} " +
                               $"esp {run.SpecLines} gen {run.GenObjs.Count} comp {run.CompileMains}/{run.CompileObjs} warn {run.Warnings} err {run.Errors} " +
                               $"cpu {Show(mon.CpuTotal)} gx {Show(mon.CpuGx)} sql {Show(mon.CpuSql)}");
                    }
                    Thread.Sleep(300);
                }
                Console.CancelKeyPress -= h;
            }
            Out(a, "");
            Out(a, run.Summary());
            return run;
        }

        static string Show(double v) => double.IsNaN(v) ? "n/d" : v.ToString("0") + "%";
    }
}
