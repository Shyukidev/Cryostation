using System.Reflection;
using BepInEx;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace Cryostation.SampleMod
{
    [BepInPlugin("com.cryostation.samplemod", "Cryostation Sample Mod", "1.0.0")]
    public sealed class CryostationSamplePlugin : BaseUnityPlugin
    {
        private void Awake()
        {
            Logger.LogInfo("Cryostation Sample Mod loaded.");
        }
    }
}
