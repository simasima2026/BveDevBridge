using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Readers for members of BVE's own (obfuscated) types that neither box nor create BveTypes wrappers.
    /// Built once and cached by the caller. A reader is null when the member does not have the expected shape,
    /// so callers can fall back or report "unavailable" instead of guessing.
    /// </summary>
    internal static class FastAccess
    {
        public static Func<object, T> Getter<T>(MethodInfo getter)
        {
            if (getter == null || getter.IsStatic || getter.GetParameters().Length != 0 || !Fits(typeof(T), getter.ReturnType)) return null;
            return Build<T>(getter.DeclaringType, getter.Name, il => il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter));
        }

        public static Func<object, T> Field<T>(FieldInfo field)
        {
            if (field == null || field.IsStatic || !Fits(typeof(T), field.FieldType)) return null;
            return Build<T>(field.DeclaringType, field.Name, il => il.Emit(OpCodes.Ldfld, field));
        }

        private static bool Fits(Type wanted, Type actual)
            => wanted == actual || (!wanted.IsValueType && !actual.IsValueType && wanted.IsAssignableFrom(actual));

        private static Func<object, T> Build<T>(Type owner, string name, Action<ILGenerator> read)
        {
            if (owner == null || owner.IsValueType) return null;
            var method = new DynamicMethod("BveDevBridge_Read_" + name, typeof(T), new[] { typeof(object) }, owner.Module, true);
            ILGenerator il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, owner);
            read(il);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)method.CreateDelegate(typeof(Func<object, T>));
        }
    }

    /// <summary>Object identity to small integer. Lookups allocate nothing; used inside per-model draw hooks.</summary>
    internal sealed class IdentityIndex
    {
        private readonly object[] keys;
        private readonly int[] values;
        private readonly int mask;
        private readonly int limit;

        public int Count { get; private set; }

        public IdentityIndex(int capacity)
        {
            int size = 16;
            while (size < capacity * 2L) size <<= 1;
            keys = new object[size];
            values = new int[size];
            mask = size - 1;
            limit = capacity;
        }

        public int Find(object key)
        {
            int i = Slot(key);
            while (true)
            {
                object k = keys[i];
                if (ReferenceEquals(k, key)) return values[i];
                if (k == null) return -1;
                i = (i + 1) & mask;
            }
        }

        /// <summary>False when the key is already present or the table is full.</summary>
        public bool TryAdd(object key, int value)
        {
            if (key == null || Count >= limit) return false;
            int i = Slot(key);
            while (keys[i] != null)
            {
                if (ReferenceEquals(keys[i], key)) return false;
                i = (i + 1) & mask;
            }
            keys[i] = key;
            values[i] = value;
            Count++;
            return true;
        }

        private int Slot(object key) => (int)((uint)RuntimeHelpers.GetHashCode(key) * 2654435769u >> 7) & mask;
    }
}
