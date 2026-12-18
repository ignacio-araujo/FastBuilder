using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FastBuilder
{
    class GxObj
    {
        public int Type, Id;
        public string Name;
        public string Module = "";          // "Updates" o "Report.Cumplo360"; vacío = Root Module
        public bool? IsMainProp;
        public bool WebComp;
        public bool IsMain;                  // calculado (propiedad + bld)
        public string ContainerType;
        public int ContainerId;
        public DateTime? LastChangeUtc;      // historial de la KB (UTC)
        public DateTime? SpecUtc;            // .sp1 del ambiente
        public double SpecSecs, GenSecs;     // tiempos históricos de GeneXus (Perf_n.dat)
        public string OwnRsp;                // rsp cuyo dll/exe es de este objeto (si tiene)

        public long Key => KbData.MakeKey(Type, Id);
        public string QualifiedName => Module.Length > 0 ? Module + "." + Name : Name;
        public string ModulePath => Module.Replace('.', '\\');
        public string TypeName => KbData.TypeName(Type);
        public bool IsProgram => KbData.ProgramTypes.Contains(Type);
        public bool IsWebObject => Type == KbData.T_TRN || Type == KbData.T_WP || Type == KbData.T_WORKPANEL;
        public override string ToString() => QualifiedName;
    }

    class ChangedItem
    {
        public GxObj Obj;
        public string Motivo;
        public bool Include = true;
        public List<GxObj> Mains = new List<GxObj>();
        public List<GxObj> SinMain = new List<GxObj>();   // web objects sin main que lo incluyen (se compilan directo)
        public int Destinos => Mains.Count + SinMain.Count;
        public DateTime When;                             // cuándo cambió (o cuándo cambió el atributo/SDT que usa)
        public bool Manual => Motivo == "Agregado a mano";
    }

    class MainItem
    {
        public GxObj Obj;
        public HashSet<GxObj> Por = new HashSet<GxObj>();
        public bool Include = true;
        public bool Directo;          // web object sin main: se especifica/genera y se compila con su .rsp
        public DateTime? DllUtc;
        public string TipoTexto => Directo ? Obj.TypeName + " · sin main" : Obj.TypeName;
        public string PorTexto => string.Join(", ", Por.Select(o => o.Name).OrderBy(s => s).Take(4)) + (Por.Count > 4 ? $" (+{Por.Count - 4})" : "");
    }

    class Analysis
    {
        public List<ChangedItem> Changed = new List<ChangedItem>();
        public List<MainItem> Mains = new List<MainItem>();
        public List<string> Notes = new List<string>();
        public DateTime LastBuildUtc;
        public DateTime? SinceUtc;     // solo cambios desde esta fecha (null = todo lo pendiente)
        public int HiddenOlder;        // pendientes más viejos que no se muestran
    }

    class KbData
    {
        public const int T_PROC = 42, T_TRN = 47, T_WP = 51, T_DP = 33, T_WORKPANEL = 52;
        public const int T_ATT = 32, T_DOM = 37, T_SDT = 44, T_TABLE = 45, T_EXO = 38, T_DSEL = 34;
        public const int T_MODULE = 112, T_FOLDER = 8;
        public static readonly int[] ProgramTypes = { T_PROC, T_TRN, T_WP, T_DP, T_WORKPANEL };
        public static readonly int[] DataTypes = { T_ATT, T_DOM, T_SDT, T_TABLE, T_EXO, T_DSEL };
        // Partes que, si cambian, cambian el objeto (sin documentación ni ayuda)
        static readonly int[] PartTypes = { 79, 81, 84, 76, 86, 85, 94, 69, 83, 123, 82, 80, 95, 78, 90, 114, 91, 93 };
        const string ModuleTypeGuid = "c88fffcd-b6f8-0000-8fec-00b5497e2117";

        public KbInfo Kb;
        public EnvInfo Env;
        public int DesignModel;
        public readonly Dictionary<long, GxObj> Objs = new Dictionary<long, GxObj>();
        public readonly Dictionary<string, List<GxObj>> ByName = new Dictionary<string, List<GxObj>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<long, List<long>> Callers = new Dictionary<long, List<long>>();
        public readonly Dictionary<string, List<string>> RspBySource = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> RspOut = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> RspSources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, GxObj> RspOwner = new Dictionary<string, GxObj>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DateTime> spec = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> bld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public DateTime LastBuildUtc;
        public int RspCount => RspOut.Count;

        public static long MakeKey(int type, int id) => ((long)type << 32) | (uint)id;

        public static string TypeName(int t)
        {
            switch (t)
            {
                case T_PROC: return "Procedure";
                case T_TRN: return "Transaction";
                case T_WP: return "Web Panel";
                case T_DP: return "Data Provider";
                case T_WORKPANEL: return "Work Panel";
                case T_ATT: return "Atributo";
                case T_DOM: return "Dominio";
                case T_SDT: return "SDT";
                case T_TABLE: return "Tabla";
                case T_EXO: return "External Object";
                case T_DSEL: return "Data Selector";
                default: return "Tipo " + t;
            }
        }

        public GxObj Get(long key) { GxObj o; return Objs.TryGetValue(key, out o) ? o : null; }

        public IEnumerable<GxObj> Find(string qualifiedOrName)
        {
            var s = (qualifiedOrName ?? "").Trim();
            int dot = s.LastIndexOf('.');
            var name = dot >= 0 ? s.Substring(dot + 1) : s;
            var module = dot >= 0 ? s.Substring(0, dot) : null;
            List<GxObj> l;
            if (!ByName.TryGetValue(name, out l)) return Enumerable.Empty<GxObj>();
            return l.Where(o => o.IsProgram && (module == null || string.Equals(o.Module, module, StringComparison.OrdinalIgnoreCase)));
        }

        // ------------------------------------------------------------------ carga

        public static KbData Load(KbInfo kb, EnvInfo env, Action<string> status)
        {
            var d = new KbData { Kb = kb, Env = env };
            var cs = kb.ConnectionString;

            status("Leyendo modelo de diseño…");
            var parent = Sql.Scalar(cs, "SELECT ModelParentId FROM UdmModel WHERE ModelId=@m", new SqlParameter("@m", env.ModelId));
            d.DesignModel = parent != null && Convert.ToInt32(parent) > 0 ? Convert.ToInt32(parent) : env.ModelId;

            status("Leyendo objetos de la KB…");
            var all = ProgramTypes.Concat(DataTypes).Concat(new[] { T_MODULE, T_FOLDER });
            var dt = Sql.Query(cs, $@"
SELECT m.EntityTypeId, m.EntityId, m.ModelEntityVersionName, v.EntityVersionProperties
FROM ModelEntityVersion m WITH (NOLOCK)
JOIN EntityVersion v WITH (NOLOCK) ON v.EntityTypeId=m.EntityTypeId AND v.EntityId=m.EntityId AND v.EntityVersionId=m.EntityVersionId
WHERE m.ModelId=@d AND m.EntityTypeId IN ({string.Join(",", all)})", 300, new SqlParameter("@d", d.DesignModel));
            var reProp = new Regex(@"<Name>(IsMain|WEB_COMP|FolderType|FolderId)</Name><Value>([^<]*)</Value>");
            foreach (DataRow r in dt.Rows)
            {
                var o = new GxObj { Type = Convert.ToInt32(r[0]), Id = Convert.ToInt32(r[1]), Name = Convert.ToString(r[2]) };
                foreach (Match m in reProp.Matches(Convert.ToString(r[3])))
                {
                    var val = m.Groups[2].Value;
                    switch (m.Groups[1].Value)
                    {
                        case "IsMain": o.IsMainProp = string.Equals(val, "True", StringComparison.OrdinalIgnoreCase); break;
                        case "WEB_COMP": o.WebComp = string.Equals(val, "Yes", StringComparison.OrdinalIgnoreCase); break;
                        case "FolderType": o.ContainerType = val; break;
                        case "FolderId": int.TryParse(val, out o.ContainerId); break;
                    }
                }
                d.Objs[o.Key] = o;
            }
            d.ResolveModules();
            foreach (var o in d.Objs.Values.Where(x => x.IsProgram || DataTypes.Contains(x.Type)))
            {
                List<GxObj> l;
                if (!d.ByName.TryGetValue(o.Name, out l)) d.ByName[o.Name] = l = new List<GxObj>();
                l.Add(o);
            }

            status("Leyendo referencias entre objetos…");
            var refs = Sql.Query(cs, $@"
SELECT r.FromEntityTypeId, r.FromEntityId, r.ToEntityTypeId, r.ToEntityId
FROM ModelCrossReference r WITH (NOLOCK)
WHERE r.ModelId=@d AND r.ReferenceType=1 AND r.LinkType=1
  AND r.FromEntityTypeId IN ({string.Join(",", ProgramTypes)})
  AND r.ToEntityTypeId IN ({string.Join(",", ProgramTypes.Concat(DataTypes))})", 300, new SqlParameter("@d", d.DesignModel));
            foreach (DataRow r in refs.Rows)
            {
                var from = MakeKey(Convert.ToInt32(r[0]), Convert.ToInt32(r[1]));
                var to = MakeKey(Convert.ToInt32(r[2]), Convert.ToInt32(r[3]));
                if (from == to) continue;
                List<long> l;
                if (!d.Callers.TryGetValue(to, out l)) d.Callers[to] = l = new List<long>();
                l.Add(from);
            }

            status("Leyendo historial de cambios…");
            var hist = Sql.Query(cs, $@"
SELECT h.EntityTypeId, h.EntityId, MAX(h.HistoryTimestamp) ts
FROM ModelEntityHistory h WITH (NOLOCK)
WHERE h.ModelId=@d AND h.HistoryOperation IN (1,2) AND h.HistoryTimestamp >= @since
  AND h.EntityTypeId IN ({string.Join(",", ProgramTypes.Concat(DataTypes))})
GROUP BY h.EntityTypeId, h.EntityId
UNION ALL
SELECT c.CompoundEntityTypeId, c.CompoundEntityId, MAX(h.HistoryTimestamp)
FROM ModelEntityHistory h WITH (NOLOCK)
JOIN EntityVersionComposition c WITH (NOLOCK) ON c.ComponentEntityTypeId=h.EntityTypeId AND c.ComponentEntityId=h.EntityId AND c.ComponentEntityVersionId=h.HistoryEntityVersionId
WHERE h.ModelId=@d AND h.HistoryOperation IN (1,2) AND h.HistoryTimestamp >= @since
  AND h.EntityTypeId IN ({string.Join(",", PartTypes)})
GROUP BY c.CompoundEntityTypeId, c.CompoundEntityId", 300,
                new SqlParameter("@d", d.DesignModel), new SqlParameter("@since", DateTime.UtcNow.AddDays(-365)));
            foreach (DataRow r in hist.Rows)
            {
                var o = d.Get(MakeKey(Convert.ToInt32(r[0]), Convert.ToInt32(r[1])));
                if (o == null || r[2] == DBNull.Value) continue;
                var ts = DateTime.SpecifyKind(Convert.ToDateTime(r[2]), DateTimeKind.Utc); // el historial guarda UTC
                if (!o.LastChangeUtc.HasValue || ts > o.LastChangeUtc) o.LastChangeUtc = ts;
            }

            status("Leyendo especificaciones (.sp1)…");
            if (Directory.Exists(env.SpcDir))
            {
                foreach (var f in new DirectoryInfo(env.SpcDir).EnumerateFiles("*.sp1", SearchOption.AllDirectories))
                {
                    var rel = f.FullName.Substring(env.SpcDir.Length + 1);
                    rel = rel.Substring(0, rel.Length - 4);
                    var t = f.LastWriteTimeUtc;
                    d.spec[rel] = t;
                    if (t > d.LastBuildUtc) d.LastBuildUtc = t;
                }
            }
            foreach (var o in d.Objs.Values.Where(x => x.IsProgram))
            {
                DateTime t;
                var rel = (o.ModulePath.Length > 0 ? o.ModulePath + "\\" : "") + o.Name;
                if (d.spec.TryGetValue(rel, out t)) o.SpecUtc = t;
            }

            status("Leyendo tiempos históricos de GeneXus…");
            d.LoadPerf();

            status("Indexando compilaciones (.rsp)…");
            d.LoadRsp();
            return d;
        }

        void ResolveModules()
        {
            var cache = new Dictionary<int, string>();
            Func<int, int, string> moduleName = null;
            moduleName = (id, depth) =>
            {
                string s;
                if (cache.TryGetValue(id, out s)) return s;
                var m = Get(MakeKey(T_MODULE, id));
                if (m == null || depth > 20 || string.Equals(m.Name, "Root Module", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(m.ContainerType))
                    s = "";
                else
                {
                    var parent = ContainerModule(m, depth + 1, moduleName);
                    s = parent.Length > 0 ? parent + "." + m.Name : m.Name;
                }
                cache[id] = s;
                return s;
            };
            foreach (var o in Objs.Values)
                if (o.IsProgram || DataTypes.Contains(o.Type))
                    o.Module = ContainerModule(o, 0, moduleName);
        }

        string ContainerModule(GxObj o, int depth, Func<int, int, string> moduleName)
        {
            if (depth > 30 || string.IsNullOrEmpty(o.ContainerType)) return "";
            if (string.Equals(o.ContainerType, ModuleTypeGuid, StringComparison.OrdinalIgnoreCase))
                return moduleName(o.ContainerId, depth);
            if (o.ContainerType.EndsWith("000000000008")) // carpeta
            {
                var f = Get(MakeKey(T_FOLDER, o.ContainerId));
                return f == null ? "" : ContainerModule(f, depth + 1, moduleName);
            }
            return "";
        }

        void LoadPerf()
        {
            if (!File.Exists(Env.PerfFile)) return;
            var clsToType = new Dictionary<int, int> { { 0, T_TRN }, { 1, T_PROC }, { 13, T_WP } };
            var re = new Regex(@"^(\d+),\d+,\d+,(\d+),(\d+)=(\d+)$");
            foreach (var line in File.ReadLines(Env.PerfFile))
            {
                var m = re.Match(line);
                if (!m.Success) continue;
                int type;
                if (!clsToType.TryGetValue(int.Parse(m.Groups[2].Value), out type)) continue;
                var o = Get(MakeKey(type, int.Parse(m.Groups[3].Value)));
                if (o == null) continue;
                var secs = long.Parse(m.Groups[4].Value) * 16 / 1e7; // GeneXus guarda ticks >> 4
                if (m.Groups[1].Value == "0") o.SpecSecs = secs; else o.GenSecs = secs;
            }
        }

        void LoadRsp()
        {
            if (!Directory.Exists(Env.WebDir)) return;
            foreach (var f in Directory.EnumerateFiles(Env.WebDir, "bld*.cs"))
                bld.Add(Path.GetFileNameWithoutExtension(f).Substring(3));
            foreach (var f in Directory.EnumerateFiles(Env.WebDir, "*.rsp"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                string[] lines;
                try { lines = File.ReadAllLines(f); } catch { continue; }
                foreach (var l in lines)
                {
                    var s = l.Trim();
                    if (s.StartsWith("/out:", StringComparison.OrdinalIgnoreCase)) RspOut[name] = s.Substring(5);
                    else if (s.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("/"))
                    {
                        List<string> lst;
                        if (!RspBySource.TryGetValue(s, out lst)) RspBySource[s] = lst = new List<string>();
                        lst.Add(name);
                        if (!RspSources.TryGetValue(name, out lst)) RspSources[name] = lst = new List<string>();
                        lst.Add(s);
                    }
                }
                if (!RspOut.ContainsKey(name)) RspOut[name] = "";
                var owner = OwnerOfCompiledName(name);
                if (owner != null)
                {
                    RspOwner[name] = owner;
                    var core = name.Substring(name.LastIndexOf('.') + 1);
                    if (owner.OwnRsp == null || (core.StartsWith("a") && !owner.Name.StartsWith("a", StringComparison.OrdinalIgnoreCase))) owner.OwnRsp = name;
                }
            }
            foreach (var o in Objs.Values.Where(x => x.IsProgram))
            {
                var hasBld = CompiledNames(o).Any(n => bld.Contains(n.Replace('.', '-')));
                o.IsMain = !o.WebComp && (o.IsMainProp == true || hasBld);
            }
        }

        /// <summary>Prefijos con que GeneXus .NET nombra lo que genera: procedimientos main "a" (y "h" si son HTTP); el resto, el nombre tal cual.</summary>
        static string[] Prefixes(GxObj o)
        {
            switch (o.Type)
            {
                case T_PROC: case T_DP: return new[] { "", "a", "h" };
                default: return new[] { "" };
            }
        }

        /// <summary>Nombres de compilación del objeto: [modulo.]prefijo+nombre (como en los .rsp y bld*.cs).</summary>
        static IEnumerable<string> CompiledNames(GxObj o)
        {
            var mod = o.Module.Length > 0 ? o.Module.ToLowerInvariant() + "." : "";
            var n = o.Name.ToLowerInvariant();
            foreach (var p in Prefixes(o)) yield return mod + p + n;
        }

        /// <summary>Objeto dueño de un .cs generado ("updates\aapplyreorganizations.cs" → Updates.ApplyReorganizations).</summary>
        public GxObj ObjectForSource(string csFile)
        {
            var n = csFile.Trim().Replace('/', '\\');
            if (n.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 3);
            return OwnerOfCompiledName(n.Replace('\\', '.'));
        }

        GxObj OwnerOfCompiledName(string rspName)
        {
            int dot = rspName.LastIndexOf('.');
            var mod = dot >= 0 ? rspName.Substring(0, dot) : "";
            var core = dot >= 0 ? rspName.Substring(dot + 1) : rspName;
            Func<string, Func<GxObj, bool>, GxObj> find = (n, ok) =>
            {
                List<GxObj> l;
                return ByName.TryGetValue(n, out l) ? l.FirstOrDefault(o => o.IsProgram && ok(o) && string.Equals(o.Module, mod, StringComparison.OrdinalIgnoreCase)) : null;
            };
            var exact = find(core, o => true);
            if (exact != null || core.Length < 2) return exact;
            return core[0] == 'a' || core[0] == 'h' ? find(core.Substring(1), o => o.Type == T_PROC || o.Type == T_DP) : null;
        }

        /// <summary>Fuentes .cs que GeneXus genera para el objeto (para buscarlas en los .rsp).</summary>
        IEnumerable<string> SourceFiles(GxObj o)
        {
            var mod = o.ModulePath.Length > 0 ? o.ModulePath.ToLowerInvariant() + "\\" : "";
            var n = o.Name.ToLowerInvariant();
            foreach (var p in Prefixes(o)) yield return mod + p + n + ".cs";
            yield return mod + n + "_bc.cs";
        }

        public bool HasOwnRsp(GxObj o) => o.OwnRsp != null && File.Exists(Path.Combine(Env.WebDir, o.OwnRsp + ".rsp"));

        /// <summary>El bld*.cs con que se compila un main (el que existe, o el que GeneXus va a generar).</summary>
        public string BldFor(GxObj o)
        {
            foreach (var n in CompiledNames(o))
                if (bld.Contains(n.Replace('.', '-'))) return "bld" + n.Replace('.', '-') + ".cs";
            var mod = o.Module.Length > 0 ? o.Module.ToLowerInvariant().Replace('.', '-') + "-" : "";
            return "bld" + mod + (o.Type == T_PROC || o.Type == T_DP ? "a" : "") + o.Name.ToLowerInvariant() + ".cs";
        }

        /// <summary>Cuántos dll/exe del ambiente son más viejos que alguna de sus fuentes (lo que falta compilar).</summary>
        public int CountOutdatedDlls()
        {
            var web = Env.WebDir;
            var cs = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in new DirectoryInfo(web).EnumerateFiles("*.cs", SearchOption.AllDirectories))
                cs[f.FullName.Substring(web.Length + 1)] = f.LastWriteTimeUtc;
            int n = 0;
            foreach (var kv in RspOut)
            {
                if (kv.Value.Length == 0) continue;
                List<string> srcs;
                if (!RspSources.TryGetValue(kv.Key, out srcs)) continue;
                var outFile = Path.Combine(web, kv.Value);
                var outTime = File.Exists(outFile) ? File.GetLastWriteTimeUtc(outFile) : DateTime.MinValue;
                foreach (var s in srcs)
                {
                    DateTime t;
                    if (cs.TryGetValue(s, out t) && t > outTime) { n++; break; }
                }
            }
            return n;
        }

        public DateTime? CompiledUtc(GxObj main)
        {
            string outp;
            if (main.OwnRsp == null || !RspOut.TryGetValue(main.OwnRsp, out outp) || outp.Length == 0) return null;
            var f = Path.Combine(Env.WebDir, outp);
            return File.Exists(f) ? File.GetLastWriteTimeUtc(f) : (DateTime?)null;
        }

        // ------------------------------------------------------------------ análisis

        /// <param name="sinceUtc">Mostrar solo lo que cambió desde esta fecha (lo agregado a mano siempre); null = todo lo pendiente.</param>
        public Analysis Analyze(IEnumerable<GxObj> extra, DateTime? sinceUtc = null)
        {
            var a = new Analysis { LastBuildUtc = LastBuildUtc, SinceUtc = sinceUtc };
            var changed = new Dictionary<long, ChangedItem>();
            var dataNotes = new List<KeyValuePair<DateTime, string>>();

            foreach (var o in Objs.Values.Where(x => x.LastChangeUtc.HasValue && x.IsProgram))
            {
                if (o.SpecUtc.HasValue && o.LastChangeUtc <= o.SpecUtc.Value.AddSeconds(2)) continue;
                if (!o.SpecUtc.HasValue && o.LastChangeUtc < LastBuildUtc.AddDays(-60)) continue; // viejo y nunca especificado
                changed[o.Key] = new ChangedItem { Obj = o, When = o.LastChangeUtc.Value, Motivo = o.SpecUtc.HasValue ? "Modificado" : "Nuevo / nunca especificado" };
            }
            foreach (var o in Objs.Values.Where(x => x.LastChangeUtc.HasValue && !x.IsProgram))
            {
                if (LastBuildUtc == DateTime.MinValue || o.LastChangeUtc <= LastBuildUtc) continue;
                // Atributo, dominio, SDT, tabla… cambiados después del último build: impactan a quienes los usan
                List<long> users;
                var n = 0;
                if (Callers.TryGetValue(o.Key, out users))
                    foreach (var u in users.Distinct())
                    {
                        var uo = Get(u);
                        if (uo == null) continue;
                        ChangedItem prev;
                        if (changed.TryGetValue(u, out prev)) { if (o.LastChangeUtc.Value > prev.When) prev.When = o.LastChangeUtc.Value; continue; }
                        changed[u] = new ChangedItem { Obj = uo, When = o.LastChangeUtc.Value, Motivo = $"Usa {o.TypeName.ToLower()} {o.Name}" };
                        n++;
                    }
                dataNotes.Add(new KeyValuePair<DateTime, string>(o.LastChangeUtc.Value, $"{o.TypeName} {o.QualifiedName} cambió: impacta a {n} objetos que lo usan."));
            }
            foreach (var o in extra ?? Enumerable.Empty<GxObj>())
            {
                ChangedItem prev;
                if (changed.TryGetValue(o.Key, out prev)) prev.Motivo = "Agregado a mano";
                else changed[o.Key] = new ChangedItem { Obj = o, When = DateTime.UtcNow, Motivo = "Agregado a mano" };
            }

            if (sinceUtc.HasValue)
            {
                // Lo pendiente de hace tiempo (de todos) no se muestra salvo que se pida
                var viejos = changed.Values.Where(c => !c.Manual && c.When < sinceUtc.Value).Select(c => c.Obj.Key).ToList();
                a.HiddenOlder = viejos.Count;
                foreach (var k in viejos) changed.Remove(k);
            }
            foreach (var dn in dataNotes)
                if (!sinceUtc.HasValue || dn.Key >= sinceUtc.Value) a.Notes.Add(dn.Value);

            foreach (var c in changed.Values)
            {
                c.Mains.AddRange(MainsFor(c.Obj, c.SinMain));
                a.Changed.Add(c);
            }
            a.Changed = a.Changed.OrderBy(c => c.Manual ? 0 : c.Motivo.StartsWith("Usa ") ? 2 : 1)
                                 .ThenByDescending(c => c.When).ToList();
            a.Mains = Targets(a.Changed);

            var sinRsp = a.Mains.Where(m => m.Directo && !HasOwnRsp(m.Obj)).Select(m => m.Obj.QualifiedName).ToList();
            if (sinRsp.Count > 0)
                a.Notes.Insert(0, $"Sin main y nunca compilados (no tienen .rsp): {string.Join(", ", sinRsp.Take(6))}{(sinRsp.Count > 6 ? "…" : "")}. " +
                                  "Se especifican y generan, pero para compilarlos hay que agregarlos a un main (ej. MegaCompilador con Objeto.Call()).");
            var directos = a.Mains.Count(m => m.Directo) - sinRsp.Count;
            if (directos > 0)
                a.Notes.Add($"{directos} objeto{(directos == 1 ? "" : "s")} sin main (ej. transacciones) se compilan directo con su .rsp después del build: no hace falta MegaCompilador.");
            if (a.Mains.Count(m => !m.Directo) > 150)
                a.Notes.Insert(0, $"Son {a.Mains.Count(m => !m.Directo)} mains: probablemente convenga Build All.");
            return a;
        }

        /// <summary>Mains (y web objects sin main) a buildear para los cambios marcados.</summary>
        public List<MainItem> Targets(IEnumerable<ChangedItem> changed)
        {
            var mains = new Dictionary<long, MainItem>();
            Action<GxObj, GxObj, bool> add = (m, por, directo) =>
            {
                MainItem mi;
                if (!mains.TryGetValue(m.Key, out mi)) mains[m.Key] = mi = new MainItem { Obj = m, Directo = directo, DllUtc = CompiledUtc(m) };
                mi.Por.Add(por);
            };
            foreach (var c in changed)
            {
                foreach (var m in c.Mains) add(m, c.Obj, false);
                foreach (var w in c.SinMain) add(w, c.Obj, true);
            }
            return mains.Values.OrderBy(m => m.Directo ? 1 : 0).ThenBy(m => m.Obj.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        bool HasMainAbove(GxObj w)
        {
            var seen = new HashSet<long> { w.Key };
            var q = new Queue<GxObj>();
            q.Enqueue(w);
            while (q.Count > 0)
            {
                var o = q.Dequeue();
                List<long> callers;
                if (!Callers.TryGetValue(o.Key, out callers)) continue;
                foreach (var k in callers)
                {
                    var c = Get(k);
                    if (c == null || !c.IsProgram || !seen.Add(k)) continue;
                    if (c.IsMain) return true;
                    q.Enqueue(c);
                }
            }
            return false;
        }

        /// <summary>
        /// Mains cuya compilación incluye al objeto. En GeneXus .NET Ev3 cada main compila su propio dll con
        /// el código de los procedimientos que llama (se copian), mientras que transacciones y web panels
        /// tienen dll propio que compila el bld del main que los usa.
        /// </summary>
        /// <param name="sinMain">Recibe los web objects no main del camino que ningún main compila (se compilan directo).</param>
        public List<GxObj> MainsFor(GxObj start, List<GxObj> sinMain = null)
        {
            var result = new HashSet<GxObj>();
            var seen = new HashSet<long>();
            var queue = new Queue<GxObj>();
            Action<GxObj> push = o => { if (o != null && o.IsProgram && seen.Add(o.Key)) queue.Enqueue(o); };

            push(start);
            // Exactos: dlls del último build que ya incluyen sus fuentes
            foreach (var src in SourceFiles(start))
            {
                List<string> rsps;
                if (!RspBySource.TryGetValue(src, out rsps)) continue;
                foreach (var r in rsps) { GxObj owner; if (RspOwner.TryGetValue(r, out owner)) push(owner); }
            }

            while (queue.Count > 0)
            {
                var o = queue.Dequeue();
                bool embedsInCallers = !o.IsWebObject; // procedimientos y data providers se copian en quien los llama
                if (o.IsMain)
                {
                    result.Add(o);
                    if (!embedsInCallers) continue; // un web object main tiene su dll; quien lo llama no lo incluye
                }
                else if (o.IsWebObject && sinMain != null && !sinMain.Contains(o) && !HasMainAbove(o))
                    sinMain.Add(o); // web object (dll propio) que ningún main compila
                List<long> callers;
                if (Callers.TryGetValue(o.Key, out callers))
                    foreach (var c in callers) push(Get(c));
            }
            return result.ToList();
        }
    }

}
