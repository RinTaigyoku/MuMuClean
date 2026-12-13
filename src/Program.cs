using System;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("MuMuClean")]
[assembly: System.Reflection.AssemblyDescription("MuMuPlayer Global 可逆去广告、更新控制与后台精简工具（Rhine Lab Edition）")]
[assembly: System.Reflection.AssemblyCompany("RinTaigyoku")]
[assembly: System.Reflection.AssemblyProduct("MuMuClean")]
[assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.0.0.0")]

namespace MuMuClean
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--self-test")
            {
                Console.WriteLine(Cleaner.SelfTest());
                return;
            }
            if (args.Length > 0 && args[0] == "--maa-check")
            {
                Console.WriteLine(Cleaner.MaaCheck());
                return;
            }
            if (args.Length > 0 && args[0] == "--ad-audit")
            {
                Console.WriteLine(new Cleaner().AdAudit());
                return;
            }
            if (args.Length >= 2 && args[0] == "--ui-self-test")
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool stress = args.Length >= 3 && args[2] == "--stress";
                MainForm.RunUiSelfTest(args[1], stress);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
