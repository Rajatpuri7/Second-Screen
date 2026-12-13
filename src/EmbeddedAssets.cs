// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Reflection;

namespace SecondScreen
{
    internal static class EmbeddedAssets
    {
        public static string BaseDir = AppDomain.CurrentDomain.BaseDirectory;

        public static byte[] Load(string name)
        {
            // 1. Prefer compiled-in embedded assembly resource (zero external file dependencies!)
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(name))
            {
                if (s != null)
                {
                    byte[] buf = new byte[s.Length];
                    int read = 0;
                    while (read < buf.Length)
                    {
                        int r = s.Read(buf, read, buf.Length - read);
                        if (r <= 0) break;
                        read += r;
                    }
                    return buf;
                }
            }
            // 2. Fallback to ui/ folder relative to BaseDir (used by Smart App Control launcher & dev mode)
            string devPath = Path.Combine(BaseDir ?? AppDomain.CurrentDomain.BaseDirectory, "ui", name);
            if (File.Exists(devPath)) return File.ReadAllBytes(devPath);
            return new byte[0];
        }

        public static string ExtractTempIcon(string tempDir)
        {
            try
            {
                Directory.CreateDirectory(tempDir);
                string icoPath = Path.Combine(tempDir, "secondscreen.ico");
                byte[] b = Load("secondscreen.ico");
                if (b.Length > 0) File.WriteAllBytes(icoPath, b);
                return File.Exists(icoPath) ? icoPath : null;
            }
            catch { return null; }
        }
    }
}
