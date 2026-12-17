using System;
using System.Collections.Generic;
using Artech.Architecture.Common.Objects;
using Artech.Architecture.Common.Services;
using Artech.Genexus.Common.Commands;
using Artech.MsBuild.Common;
using Artech.Udm.Framework;

namespace FastBuilder.Tasks
{
    /// <summary>
    /// "Build with these only" con varios objetos en una sola pasada: igual que la tarea BuildOne de GeneXus
    /// (mismas opciones), pero con una lista de objetos. Así se calcula, especifica, genera y compila una sola vez.
    /// </summary>
    public class BuildVarios : ArtechTask
    {
        const string Section = "Build Varios Task";

        /// <summary>Objetos separados por ';' (Modulo.Objeto para los de módulos).</summary>
        public string ObjectNames { get; set; }
        public bool BuildCalled { get; set; } = true;
        public bool ForceRebuild { get; set; }

        public override bool Execute()
        {
            if (KB == null || string.IsNullOrEmpty(ObjectNames)) return false;
            bool ok = true;
            OutputSubscribe();
            try
            {
                CommonServices.Output.StartSection(Section, Section);
                try
                {
                    var keys = new List<EntityKey>();
                    foreach (var raw in ObjectNames.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var name = raw.Trim();
                        if (name.Length == 0) continue;
                        var obj = ObjectHelper.Get(KB.DesignModel, name);
                        if (obj == null)
                        {
                            CommonServices.Output.AddErrorLine("FastBuilder: no existe el objeto " + name);
                            ok = false;
                            continue;
                        }
                        keys.Add(obj.Key);
                    }
                    if (keys.Count > 0)
                    {
                        var target = KB.DesignModel.Environment.TargetModel;
                        var opts = (BuildOptions)0x38E0; // Specify | Generate | Compile | ContinueOnError (igual que BuildOne)
                        if (BuildCalled) opts |= BuildOptions.BuildCalled;
                        if (ForceRebuild) opts |= BuildOptions.Rebuild;
                        var cmd = BuildCommandFactory.Factory.Create(new BuildArgs(new DevelopmentWorkingSet(target), opts, keys));
                        ok = cmd.Do() && ok;
                    }
                }
                catch (Exception ex)
                {
                    CommonServices.Output.AddErrorLine(ex.Message);
                    ok = false;
                }
                finally
                {
                    CommonServices.Output.EndSection(Section, Section, ok);
                }
            }
            finally
            {
                OutputUnsubscribe();
            }
            return ok;
        }
    }
}
