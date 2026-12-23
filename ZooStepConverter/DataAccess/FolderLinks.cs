using System;
using System.IO;
using System.Runtime.InteropServices;

namespace ZooStepConverter.DataAccess
{
    /// <summary>
    /// Data Access Layer: Recognises folders that are links to somewhere else (junctions and symbolic links).
    /// </summary>
    public static class FolderLinks
    {
        private const uint MountPointTag = 0xA0000003;
        private const uint SymlinkTag = 0xA000000C;

        // OneDrive folders carry the ReparsePoint attribute as well, so the attribute alone is
        // not enough: the tag tells real links apart from cloud folders.
        public static bool IsLink(string dir)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0) return false;
            FindData data;
            IntPtr handle = FindFirstFile(dir, out data);
            if (handle == new IntPtr(-1)) return false;
            FindClose(handle);
            return data.ReparseTag == MountPointTag || data.ReparseTag == SymlinkTag;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created;
            public System.Runtime.InteropServices.ComTypes.FILETIME Accessed;
            public System.Runtime.InteropServices.ComTypes.FILETIME Written;
            public uint SizeHigh;
            public uint SizeLow;
            public uint ReparseTag;
            public uint Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFile(string path, out FindData data);

        [DllImport("kernel32.dll")]
        private static extern bool FindClose(IntPtr handle);
    }
}
