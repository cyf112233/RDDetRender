// BepInEx 5 entry point for RD DetRender.
// The old installation used RuntimeInitializeOnLoads.json to call Bootstrap.Init(); a standard mod
// loads through BepInEx instead, so the plugin only forwards Awake() to that same bootstrap.

using BepInEx;

namespace RDDetRender
{
    [BepInPlugin("com.detrender.rd", "RD DetRender", "1.2.0")]
    public sealed class DetRenderPlugin : BaseUnityPlugin
    {
        private void Awake()
        {
            Logger.LogInfo("RD DetRender plugin loaded; starting renderer");
            Bootstrap.Init();
        }
    }
}
