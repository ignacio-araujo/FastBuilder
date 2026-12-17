using System;
using System.IO;
using System.Reflection;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace FastBuilder.Tasks
{
    /// <summary>
    /// Se ejecuta antes que todo: permite que FastBuilder.Tasks.dll (que está fuera de la carpeta de GeneXus)
    /// encuentre las dll de GeneXus que ya cargó MSBuild.
    /// </summary>
    public class FBInit : Task
    {
        static string gxDir;

        [Required]
        public string GxDir { get; set; }

        public override bool Execute()
        {
            if (gxDir == null)
            {
                gxDir = GxDir.TrimEnd('\\');
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            }
            return true;
        }

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                    return a;
            foreach (var dir in new[] { gxDir, Path.Combine(gxDir, "Packages") })
                foreach (var ext in new[] { ".dll", ".exe" })
                {
                    var f = Path.Combine(dir, name + ext);
                    if (File.Exists(f)) return Assembly.LoadFrom(f);
                }
            return null;
        }
    }
}
