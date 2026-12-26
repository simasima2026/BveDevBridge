using System;
using System.Collections.Generic;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Machine code placed in front of a few IDirect3DDevice9 methods to count what really reaches Direct3D.
    /// Each stub adds to counters in a data page and jumps to the original method; no managed transition happens,
    /// which keeps the cost at a few nanoseconds per call. Only volatile registers that carry no argument are used.
    /// Pure byte generation: tests/ProfilerSmoke runs the bytes on x64 and x86.
    /// </summary>
    internal static class D3D9Stubs
    {
        // Data page layout (bytes from its start). Every counter is 64-bit.
        public const int DrawPrimitive = 0x00, DrawIndexedPrimitive = 0x08, DrawPrimitiveUP = 0x10, DrawIndexedPrimitiveUP = 0x18;
        public const int PrimitivesByType = 0x20;          // [D3DPRIMITIVETYPE & 7], 8 entries
        public const int VertexRange = 0x60;               // sum of NumVertices of the indexed draws
        public const int SetTexture = 0x68, TextureChange = 0x70, LastTexture = 0x78;
        public const int SetMaterial = 0x80, SetTransform = 0x88, SetRenderState = 0x90, SetStreamSource = 0x98, SetIndices = 0xA0;
        public const int CounterBytes = 0xA8;
        public const int Originals = 0x100;                // original function pointers, one 8-byte slot per hook
        public const int DataBytes = 0x200;

        public struct Hook
        {
            public string Name;
            public int VtableIndex;
            public int Counter;
        }

        /// <summary>Order defines the slot in <see cref="Originals"/>. Indexes are those of IDirect3DDevice9 in d3d9.h.</summary>
        public static readonly Hook[] Hooks =
        {
            new Hook { Name = "DrawPrimitive", VtableIndex = 81, Counter = DrawPrimitive },
            new Hook { Name = "DrawIndexedPrimitive", VtableIndex = 82, Counter = DrawIndexedPrimitive },
            new Hook { Name = "DrawPrimitiveUP", VtableIndex = 83, Counter = DrawPrimitiveUP },
            new Hook { Name = "DrawIndexedPrimitiveUP", VtableIndex = 84, Counter = DrawIndexedPrimitiveUP },
            new Hook { Name = "SetTexture", VtableIndex = 65, Counter = SetTexture },
            new Hook { Name = "SetMaterial", VtableIndex = 49, Counter = SetMaterial },
            new Hook { Name = "SetTransform", VtableIndex = 44, Counter = SetTransform },
            new Hook { Name = "SetRenderState", VtableIndex = 57, Counter = SetRenderState },
            new Hook { Name = "SetStreamSource", VtableIndex = 100, Counter = SetStreamSource },
            new Hook { Name = "SetIndices", VtableIndex = 104, Counter = SetIndices },
        };

        public static byte[] Build(int hook, bool x64, long data) => x64 ? Build64(hook, data) : Build32(hook, (uint)data);

        // Windows x64: this=rcx, args=edx, r8, r9, then [rsp+28h], [rsp+30h], [rsp+38h]. Free: rax, r10, r11.
        private static byte[] Build64(int hook, long data)
        {
            var c = new Code();
            c.Add(0x49, 0xBA).Int64(data);                                    // mov r10, data
            c.Add(0x49, 0xFF, 0x82).Int32(Hooks[hook].Counter);               // inc qword [r10+counter]
            switch (Hooks[hook].Name)
            {
                case "DrawPrimitive": c.Add(0x45, 0x8B, 0xD9); Primitives64(c); break;              // mov r11d, r9d
                case "DrawPrimitiveUP": c.Add(0x45, 0x8B, 0xD8); Primitives64(c); break;            // mov r11d, r8d
                case "DrawIndexedPrimitive":
                    c.Add(0x44, 0x8B, 0x5C, 0x24, 0x38); Primitives64(c);                           // mov r11d, [rsp+38h]
                    c.Add(0x44, 0x8B, 0x5C, 0x24, 0x28).Add(0x4D, 0x01, 0x5A, VertexRange);         // mov r11d, [rsp+28h]; add
                    break;
                case "DrawIndexedPrimitiveUP":
                    c.Add(0x44, 0x8B, 0x5C, 0x24, 0x28); Primitives64(c);                           // mov r11d, [rsp+28h]
                    c.Add(0x45, 0x8B, 0xD9).Add(0x4D, 0x01, 0x5A, VertexRange);                     // mov r11d, r9d; add
                    break;
                case "SetTexture":
                    c.Add(0x85, 0xD2).Add(0x75, 14);                          // test edx, edx; jne end   (stage 0 only)
                    c.Add(0x4D, 0x3B, 0x42, LastTexture).Add(0x74, 8);        // cmp r8, [r10+last]; je end
                    c.Add(0x4D, 0x89, 0x42, LastTexture);                     // mov [r10+last], r8
                    c.Add(0x49, 0xFF, 0x42, TextureChange);                   // inc qword [r10+change]
                    break;
            }
            c.Add(0x41, 0xFF, 0xA2).Int32(Originals + hook * 8);              // jmp [r10+original]
            return c.ToArray();
        }

        private static void Primitives64(Code c)
            => c.Add(0x8B, 0xC2).Add(0x83, 0xE0, 0x07).Add(0x4D, 0x01, 0x5C, 0xC2, PrimitivesByType); // eax = edx & 7; add [r10+rax*8+..], r11

        // x86 stdcall: this=[esp+4], first argument=[esp+8]. Free: eax, ecx, edx.
        private static byte[] Build32(int hook, uint data)
        {
            var c = new Code();
            c.Add(0xB9).Int32(unchecked((int)data));                          // mov ecx, data
            Increment32(c, Hooks[hook].Counter);
            switch (Hooks[hook].Name)
            {
                case "DrawPrimitive": Primitives32(c, 0x10); break;
                case "DrawPrimitiveUP": Primitives32(c, 0x0C); break;
                case "DrawIndexedPrimitive": Primitives32(c, 0x1C); Vertices32(c, 0x14); break;
                case "DrawIndexedPrimitiveUP": Primitives32(c, 0x14); Vertices32(c, 0x10); break;
                case "SetTexture":
                    c.Add(0x83, 0x7C, 0x24, 0x08, 0x00).Add(0x75, 20);        // cmp dword [esp+8], 0; jne end
                    c.Add(0x8B, 0x44, 0x24, 0x0C);                            // mov eax, [esp+0Ch]
                    c.Add(0x3B, 0x41, LastTexture).Add(0x74, 11);             // cmp eax, [ecx+last]; je end
                    c.Add(0x89, 0x41, LastTexture);                           // mov [ecx+last], eax
                    c.Add(0x83, 0x41, TextureChange, 0x01).Add(0x83, 0x51, TextureChange + 4, 0x00);
                    break;
            }
            c.Add(0xFF, 0xA1).Int32(Originals + hook * 8);                    // jmp [ecx+original]
            return c.ToArray();
        }

        private static void Increment32(Code c, int offset)
            => c.Add(0x83, 0x81).Int32(offset).Add(0x01).Add(0x83, 0x91).Int32(offset + 4).Add(0x00); // add/adc dword [ecx+disp32]

        private static void Primitives32(Code c, byte countArg)
        {
            c.Add(0x8B, 0x54, 0x24, 0x08).Add(0x83, 0xE2, 0x07);              // mov edx, [esp+8]; and edx, 7
            c.Add(0x8B, 0x44, 0x24, countArg);                                // mov eax, [esp+count]
            c.Add(0x01, 0x44, 0xD1, PrimitivesByType).Add(0x83, 0x54, 0xD1, PrimitivesByType + 4, 0x00);
        }

        private static void Vertices32(Code c, byte arg)
            => c.Add(0x8B, 0x44, 0x24, arg).Add(0x01, 0x41, VertexRange).Add(0x83, 0x51, VertexRange + 4, 0x00);

        private sealed class Code
        {
            private readonly List<byte> bytes = new List<byte>(96);
            public Code Add(params byte[] b) { bytes.AddRange(b); return this; }
            public Code Int32(int v) { bytes.AddRange(BitConverter.GetBytes(v)); return this; }
            public Code Int64(long v) { bytes.AddRange(BitConverter.GetBytes(v)); return this; }
            public byte[] ToArray() => bytes.ToArray();
        }
    }
}
