using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using SlimDX.Direct3D9;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Counts the Direct3D 9 calls of BVE's device while a profile runs. The device's method table is changed in memory
    /// only (no file of BVE is touched) and put back when the profile ends. UI thread only, like all of BVE's drawing.
    /// </summary>
    internal static unsafe class D3D9Counters
    {
        private static byte* data;
        private static IntPtr[] stubs;
        private static IntPtr* table;
        private static Device owner;
        private static IntPtr pointer;

        public static bool Installed { get; private set; }

        /// <summary>BVE released the device while it was hooked; counting ended there.</summary>
        public static bool DeviceLost { get; private set; }

        /// <summary>How often Direct3D itself had put an entry back and it was hooked again.</summary>
        public static int Rehooked { get; private set; }

        /// <summary>Entries that another program (an overlay, a capture tool) took over. They are left to it; see <see cref="Hook"/>.</summary>
        public static int Foreign { get; private set; }

        private static IntPtr[] foreign;

        public static bool Install(Device device, out string error)
        {
            error = null;
            if (Installed) return true;
            if (device == null || device.Disposed) { error = "No Direct3D device"; return false; }
            try
            {
                Prepare();
                for (int i = 0; i < D3D9Stubs.CounterBytes; i++) data[i] = 0;
                Rehooked = Foreign = 0;
                foreign = new IntPtr[stubs.Length];
                DeviceLost = false;
                owner = device;
                pointer = device.ComPointer;
                table = *(IntPtr**)pointer;
                Installed = true;
                for (int i = 0; i < stubs.Length; i++) Hook(i);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                Uninstall();
                return false;
            }
        }

        public static void Uninstall()
        {
            if (!Installed) return;
            bool alive = Alive;
            Installed = false;
            for (int i = 0; alive && i < stubs.Length; i++)
            {
                IntPtr* entry = table + D3D9Stubs.Hooks[i].VtableIndex;
                // If something hooked on top of us, leave its entry alone. Our stub stays valid and only forwards.
                try { if (*entry == stubs[i]) Write(entry, Original(i)); }
                catch (Win32Exception) { }
            }
            table = null;
            owner = null;
        }

        /// <summary>The method table can live inside the device object, so it must not be touched once the device is gone.</summary>
        private static bool Alive => owner != null && !owner.Disposed && owner.ComPointer == pointer;

        /// <summary>Call once per frame: hooks again any entry that was overwritten since the last frame.</summary>
        public static void Verify()
        {
            if (!Installed) return;
            if (!Alive)
            {
                DeviceLost = true;
                Uninstall();
                return;
            }
            for (int i = 0; i < stubs.Length; i++)
            {
                IntPtr current = table[D3D9Stubs.Hooks[i].VtableIndex];
                if (current == stubs[i] || current == foreign[i]) continue;
                if (Hook(i)) Rehooked++;
            }
        }

        public static long Read(int counter) => Installed ? *(long*)(data + counter) : 0;

        public static long DrawCalls => Installed
            ? *(long*)(data + D3D9Stubs.DrawPrimitive) + *(long*)(data + D3D9Stubs.DrawIndexedPrimitive)
              + *(long*)(data + D3D9Stubs.DrawPrimitiveUP) + *(long*)(data + D3D9Stubs.DrawIndexedPrimitiveUP)
            : 0;

        /// <summary>Triangle lists, strips and fans; lines and points are not triangles.</summary>
        public static long Triangles => Installed
            ? *(long*)(data + D3D9Stubs.PrimitivesByType + 4 * 8) + *(long*)(data + D3D9Stubs.PrimitivesByType + 5 * 8)
              + *(long*)(data + D3D9Stubs.PrimitivesByType + 6 * 8)
            : 0;

        private static IntPtr Original(int hook) => *(IntPtr*)(data + D3D9Stubs.Originals + hook * 8);

        /// <summary>
        /// Once a stub has been in the table, another program may have saved it as "the original" and put itself in front.
        /// Going in front of that again would make the two call each other for ever, so after the first time only
        /// functions of Direct3D itself are accepted. The other program normally still calls us, and counting goes on.
        /// </summary>
        private static bool Hook(int i)
        {
            IntPtr* entry = table + D3D9Stubs.Hooks[i].VtableIndex;
            IntPtr current = *entry, known = Original(i);
            if (current == stubs[i]) return false;
            if (known != IntPtr.Zero && current != known && !IsDirect3D(current))
            {
                foreign[i] = current;
                Foreign++;
                return false;
            }
            *(IntPtr*)(data + D3D9Stubs.Originals + i * 8) = current; // before the entry, so the stub never jumps to nothing
            Write(entry, stubs[i]);
            return true;
        }

        private static bool IsDirect3D(IntPtr function)
            => GetModuleHandleEx(0x4 | 0x2 /* FROM_ADDRESS | UNCHANGED_REFCOUNT */, function, out IntPtr module) && module != IntPtr.Zero && module == GetModuleHandle("d3d9.dll");

        /// <summary>The stubs are made once per process and never freed: another hook may keep pointing at them.</summary>
        private static void Prepare()
        {
            if (stubs != null) return;
            const int spacing = 128;
            int codeBytes = spacing * D3D9Stubs.Hooks.Length;
            data = (byte*)Allocate(D3D9Stubs.DataBytes);
            byte* code = (byte*)Allocate(codeBytes);
            var made = new IntPtr[D3D9Stubs.Hooks.Length];
            for (int i = 0; i < made.Length; i++)
            {
                byte[] bytes = D3D9Stubs.Build(i, IntPtr.Size == 8, (long)data);
                if (bytes.Length > spacing) throw new InvalidOperationException("Stub too long");
                Marshal.Copy(bytes, 0, (IntPtr)(code + i * spacing), bytes.Length);
                made[i] = (IntPtr)(code + i * spacing);
            }
            // Never writable and executable at the same time.
            if (!VirtualProtect((IntPtr)code, (UIntPtr)(uint)codeBytes, PageExecuteRead, out _)) throw new Win32Exception();
            FlushInstructionCache(GetCurrentProcess(), (IntPtr)code, (UIntPtr)(uint)codeBytes);
            stubs = made;
        }

        private static IntPtr Allocate(int bytes)
        {
            IntPtr p = VirtualAlloc(IntPtr.Zero, (UIntPtr)(uint)bytes, 0x3000 /* MEM_COMMIT | MEM_RESERVE */, PageReadWrite);
            if (p == IntPtr.Zero) throw new Win32Exception();
            return p;
        }

        private static void Write(IntPtr* entry, IntPtr value)
        {
            if (!VirtualProtect((IntPtr)entry, (UIntPtr)(uint)IntPtr.Size, PageReadWrite, out uint old)) throw new Win32Exception();
            *entry = value;
            VirtualProtect((IntPtr)entry, (UIntPtr)(uint)IntPtr.Size, old, out _);
        }

        private const uint PageReadWrite = 0x04, PageExecuteRead = 0x20;

        [DllImport("kernel32", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint old);

        [DllImport("kernel32", EntryPoint = "GetModuleHandleExW")]
        private static extern bool GetModuleHandleEx(uint flags, IntPtr address, out IntPtr module);

        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);

        [DllImport("kernel32")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32")]
        private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);
    }
}
