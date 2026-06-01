using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using Grasshopper.Kernel;

[assembly: AssemblyTitle("AgentGrasshopper")]
[assembly: AssemblyVersion("0.1.0")]

public class AgentGrasshopper_AssemblyInfo : GH_AssemblyInfo
{
    private static readonly AgentGrasshopper.AgentGrasshopperServer _server;
    private static Bitmap _icon;

    static AgentGrasshopper_AssemblyInfo()
    {
        try
        {
            _server = new AgentGrasshopper.AgentGrasshopperServer();
            _server.Start();
        }
        catch { }

        // 从嵌入资源加载图标（AgentGrasshopper.assets.icon.png）
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream("AgentGrasshopper.assets.icon.png"))
            {
                if (stream != null)
                {
                    _icon = new Bitmap(stream);
                }
            }
        }
        catch { }
    }

    public override string Name => "AgentGrasshopper";
    public override string Description => "Agent Grasshopper bridge via TCP";
    public override Bitmap Icon => _icon ?? base.Icon;
    public override string Version => "0.1.0";
    public override Guid Id => new Guid("A1B2C3D4-E5F6-7890-ABCD-EF1234567890");
}
