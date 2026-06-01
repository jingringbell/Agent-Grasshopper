using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;

namespace AgentGrasshopper
{
    public class BridgeStatusIndicator : GH_Component
    {
        private static Bitmap _icon;

        static BridgeStatusIndicator()
        {
            try
            {
                var asm = System.Reflection.Assembly.GetExecutingAssembly();
                using (var stream = asm.GetManifestResourceStream("AgentGrasshopper.assets.icon.png"))
                {
                    if (stream != null) _icon = new Bitmap(stream);
                }
            }
            catch { }
        }

        private Timer _refreshTimer;
        private const int RefreshIntervalMs = 1000;

        public BridgeStatusIndicator()
            : base("Bridge Status", "Agent", "Shows AgentGrasshopper agent connection state (green = server alive + recent activity, gray = idle/stopped)", "AgentGrasshopper", "Status")
        {
            _refreshTimer = new Timer(_ =>
            {
                try
                {
                    ExpireSolution(false);
                }
                catch { }
            }, null, RefreshIntervalMs, RefreshIntervalMs);
        }

        public override void CreateAttributes()
        {
            m_attributes = new BridgeStatusAttributes(this);
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddBooleanParameter("Running", "R", "True if AgentGrasshopper TCP server is listening", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Clients", "C", "Number of currently connected agent clients", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "S", "Human-readable status string", GH_ParamAccess.item);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var server = AgentGrasshopperServer.Instance;
            bool running = server?.IsRunning ?? false;
            int clients = server?.ConnectedClientCount ?? 0;
            string status = running
                ? (clients > 0 ? $"Online · {clients} client(s) · {server.TotalRequestsReceived} reqs total" : $"Listening · 0 clients · last: {FormatTime(server.LastClientConnectedAt)}")
                : "Server not running (reinstall plugin or check log)";

            DA.SetData(0, running);
            DA.SetData(1, clients);
            DA.SetData(2, status);

            if (!running)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "AgentGrasshopper TCP server is not running. Check that the .gha is properly loaded.");
            }
            else
            {
                ClearRuntimeMessages();
            }
        }

        protected override Bitmap Icon => _icon;

        public override Guid ComponentGuid => new Guid("B1E2F3A4-5C6D-7890-ABCD-EF1234567890");

        private static string FormatTime(DateTime? dt)
        {
            if (!dt.HasValue) return "never";
            var ago = DateTime.Now - dt.Value;
            if (ago.TotalSeconds < 60) return $"{(int)ago.TotalSeconds}s ago";
            if (ago.TotalMinutes < 60) return $"{(int)ago.TotalMinutes}m ago";
            return $"{(int)ago.TotalHours}h ago";
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _refreshTimer?.Dispose();
            _refreshTimer = null;
            base.RemovedFromDocument(document);
        }
    }

    public class BridgeStatusAttributes : GH_ComponentAttributes
    {
        private const int DotSize = 14;
        private const int DotMargin = 6;

        public BridgeStatusAttributes(BridgeStatusIndicator owner) : base(owner) { }

        private static readonly Color ColorGray = Color.FromArgb(120, 120, 120);
        private static readonly Color ColorGreen = Color.FromArgb(76, 195, 112);
        private static readonly Color ColorYellow = Color.FromArgb(255, 193, 7);

        private Color GetDotColor()
        {
            var server = AgentGrasshopperServer.Instance;
            if (server == null || !server.IsRunning) return ColorGray;

            var owner = Owner as BridgeStatusIndicator;
            var level = owner?.RuntimeMessageLevel ?? GH_RuntimeMessageLevel.Blank;
            if (level == GH_RuntimeMessageLevel.Warning || level == GH_RuntimeMessageLevel.Error)
                return ColorYellow;

            return ColorGreen;
        }

        protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
        {
            base.Render(canvas, graphics, channel);

            if (channel != GH_CanvasChannel.Objects) return;

            var dotRect = new RectangleF(
                Bounds.Right - DotSize - DotMargin,
                Bounds.Top + DotMargin,
                DotSize, DotSize);

            var color = GetDotColor();
            using (var outerGlow = new SolidBrush(Color.FromArgb(40, color)))
            {
                graphics.FillEllipse(outerGlow,
                    dotRect.X - 2, dotRect.Y - 2, dotRect.Width + 4, dotRect.Height + 4);
            }
            using (var dot = new SolidBrush(color))
            {
                graphics.FillEllipse(dot, dotRect);
            }
            using (var border = new Pen(Color.FromArgb(200, 0, 0, 0), 1f))
            {
                graphics.DrawEllipse(border, dotRect);
            }
        }
    }
}
