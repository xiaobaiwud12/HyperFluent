using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Guest-only x64 ABI: dokany v2.1.0.1000 dokan/dokan.h. No backing directory.
public static class OemVfs
{
    const string Dll = @"C:\HyperFluentLab\dokan2.dll";
    const string Drive = "R:";
    const string Leaf = @"\hf-probe.bin";
    const int Missing = unchecked((int)0xc0000034);
    static readonly byte[] Data = Encoding.ASCII.GetBytes("HF01");
    static int reads, writes, finds;

    [DllImport(Dll)] static extern void DokanInit();
    [DllImport(Dll)] static extern void DokanShutdown();
    [DllImport(Dll)] static extern uint DokanVersion();
    [DllImport(Dll)] static extern uint DokanDriverVersion();
    [DllImport(Dll)] static extern IntPtr DokanGetMountPointList(bool uncOnly, out uint count);
    [DllImport(Dll)] static extern void DokanReleaseMountPointList(IntPtr list);
    [DllImport(Dll)] static extern int DokanCreateFileSystem(IntPtr options, IntPtr operations, out IntPtr instance);
    [DllImport(Dll)] static extern void DokanCloseHandle(IntPtr instance);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern uint QueryDosDevice(string name, StringBuilder target, int size);

    delegate int Create(IntPtr name, IntPtr security, uint access, uint attributes, uint share,
                        uint disposition, uint options, IntPtr info);
    delegate int Transfer(IntPtr name, IntPtr buffer, int length, out int done, long offset, IntPtr info);
    delegate int Query(IntPtr name, IntPtr result, IntPtr info);
    delegate int Fill(IntPtr data, IntPtr info);
    delegate void Close(IntPtr name, IntPtr info);
    delegate int Flush(IntPtr name, IntPtr info);

    static bool IsFile(IntPtr name)
    {
        return String.Equals(Marshal.PtrToStringUni(name), Leaf, StringComparison.OrdinalIgnoreCase);
    }

    static int Open(IntPtr name, IntPtr security, uint access, uint attributes, uint share,
                    uint disposition, uint options, IntPtr info)
    {
        bool root = Marshal.PtrToStringUni(name) == @"\";
        if (!root && !IsFile(name)) return Missing;
        Marshal.WriteByte(info, 36, (byte)(root ? 1 : 0)); // DOKAN_FILE_INFO.IsDirectory
        return 0;
    }

    static int Read(IntPtr name, IntPtr buffer, int length, out int done, long offset, IntPtr info)
    {
        done = 0;
        if (!IsFile(name) || offset < 0 || length < 0) return Missing;
        if (offset >= Data.Length) return 0;
        done = Math.Min(length, Data.Length - (int)offset);
        Marshal.Copy(Data, (int)offset, buffer, done);
        reads++;
        return 0;
    }

    static int Write(IntPtr name, IntPtr buffer, int length, out int done, long offset, IntPtr info)
    {
        done = 0;
        if (!IsFile(name) || offset != 0 || length < Data.Length) return Missing;
        Marshal.Copy(buffer, Data, 0, Data.Length);
        done = Data.Length;
        writes++;
        return 0;
    }

    static int Stat(IntPtr name, IntPtr result, IntPtr info)
    {
        bool root = Marshal.PtrToStringUni(name) == @"\";
        if (!root && !IsFile(name)) return Missing;
        // BY_HANDLE_FILE_INFORMATION
        Marshal.WriteInt32(result, 0, root ? 16 : 128);
        Marshal.WriteInt32(result, 36, root ? 0 : Data.Length);
        Marshal.WriteInt32(result, 40, 1);
        Marshal.WriteInt32(result, 48, root ? 1 : 2);
        return 0;
    }

    static int Find(IntPtr name, IntPtr callback, IntPtr info)
    {
        if (Marshal.PtrToStringUni(name) != @"\") return Missing;
        var entry = new byte[592]; // WIN32_FIND_DATAW
        entry[0] = 128;
        entry[32] = (byte)Data.Length;
        Encoding.Unicode.GetBytes(Leaf.Substring(1)).CopyTo(entry, 44);
        var pin = GCHandle.Alloc(entry, GCHandleType.Pinned);
        try
        {
            var fill = (Fill)Marshal.GetDelegateForFunctionPointer(callback, typeof(Fill));
            finds++;
            return fill(pin.AddrOfPinnedObject(), info);
        }
        finally { pin.Free(); }
    }

    static string Mounts()
    {
        uint count;
        IntPtr list = DokanGetMountPointList(false, out count);
        if (list == IntPtr.Zero) return "null/" + count;
        DokanReleaseMountPointList(list);
        return "list/" + count;
    }

    static bool Assigned(string name)
    {
        return QueryDosDevice(name, new StringBuilder(1024), 1024) > 0;
    }

    public static void Probe(bool installed, Action<string> log)
    {
        if (Environment.MachineName != "HF-LAB" || IntPtr.Size != 8 || Assigned(Drive))
            throw new InvalidOperationException("Requires a disposable x64 guest and free R:");
        DokanInit();
        var options = new byte[8192];
        var table = new IntPtr[25];
        var config = GCHandle.Alloc(options, GCHandleType.Pinned);
        var operations = GCHandle.Alloc(table, GCHandleType.Pinned);
        var point = Marshal.StringToHGlobalUni(Drive);
        var callbacks = new Delegate[] {
            new Create(Open), new Close(delegate {}), new Close(delegate {}),
            new Transfer(Read), new Transfer(Write), new Flush(delegate { return 0; }),
            new Query(Stat), new Query(Find)
        };
        try
        {
            string before = Mounts();
            uint api = DokanVersion(), driver = DokanDriverVersion();
            bool device = Assigned("VirtualFileSystem_2");
            log("api=" + api + " driver=" + driver + " device=" + device + " mounts=" + before);
            if (api != 210 || driver != (installed ? 400 : 0) || device != installed || before != "null/0")
                throw new IOException("unexpected VFS baseline");
            // DOKAN_OPTIONS: version 210, single worker, current session only.
            options[0] = 210;
            options[2] = 1;
            options[4] = 128;
            Marshal.WriteIntPtr(config.AddrOfPinnedObject(), 16, point);
            for (int i = 0; i < callbacks.Length; i++)
                table[i] = Marshal.GetFunctionPointerForDelegate(callbacks[i]);
            IntPtr instance;
            int status = DokanCreateFileSystem(config.AddrOfPinnedObject(), operations.AddrOfPinnedObject(), out instance);
            log("create=" + status);
            if (!installed && status == -3) return;
            if (status != 0) throw new IOException("unexpected mount failure");
            try
            {
                if (!installed) throw new IOException("mounted without VFS");
                string mounted = Mounts();
                log("mounted=" + mounted);
                if (mounted != "list/1") throw new IOException("unexpected mount count");
                var files = Directory.GetFiles(Drive + @"\");
                if (files.Length != 1 || files[0] != Drive + Leaf || finds == 0)
                    throw new IOException("directory enumeration");
                log("enumerated=1");
                if (Encoding.ASCII.GetString(File.ReadAllBytes(files[0])) != "HF01" || reads == 0)
                    throw new IOException("initial read");
                log("read=HF01");
                using (var stream = new FileStream(files[0], FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    stream.Write(Encoding.ASCII.GetBytes("HF02"), 0, 4);
                    stream.Flush(true);
                }
                if (Encoding.ASCII.GetString(File.ReadAllBytes(files[0])) != "HF02" ||
                    Encoding.ASCII.GetString(Data) != "HF02" || writes == 0)
                    throw new IOException("write or readback");
                log("write-readback=HF02 callbacks=" + finds + "/" + reads + "/" + writes);
            }
            finally { DokanCloseHandle(instance); }
            string after = Mounts();
            if (Assigned(Drive) || after != before) throw new IOException("mount still present");
            log("released=" + after);
        }
        finally
        {
            DokanShutdown();
            GC.KeepAlive(callbacks);
            Marshal.FreeHGlobal(point);
            operations.Free();
            config.Free();
        }
    }
}
