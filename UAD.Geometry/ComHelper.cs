using System.Runtime.InteropServices;

namespace UAD.Geometry
{
    public static class ComHelper
    {
        public static void SafeRelease(params object[] comObjects)
        {
            if (comObjects == null) return;
            foreach (object obj in comObjects)
            {
                if (obj != null && Marshal.IsComObject(obj))
                {
                    try { Marshal.ReleaseComObject(obj); }
                    catch { }
                }
            }
        }
    }
}
