// Writes src\AgentBridge.ico from Brand.Draw. Build: see tools\make-icon.cmd
namespace AgentBridge
{
    static class MakeIcon
    {
        static void Main(string[] args)
        {
            Brand.WriteIco(args.Length > 0 ? args[0] : "AgentBridge.ico", new[] { 16, 20, 24, 32, 40, 48, 64, 256 });
        }
    }
}
