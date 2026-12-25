using System;

namespace com.github.yukon39.DebugBSL.Client.Internal
{
    internal static class CoverageTrace
    {
        private const string Variable = "COVERAGEBSL_TRACE";

        public static bool Enabled { get; } =
            Environment.GetEnvironmentVariable(Variable) is "1" or "true";

        public static void Write(string message)
        {
            if (Enabled)
                Console.Error.WriteLine($"[{DateTime.UtcNow:O}] CoverageBSL {message}");
        }
    }
}
