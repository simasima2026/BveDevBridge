using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace BveDevBridge.Profiling
{
    /// <summary>
    /// Walks the .NET objects that can be reached from given starting points and static fields, breadth first, to answer two
    /// questions: through which fields is an object of a closed scenario still referred to, and which types take the memory.
    /// Only reads fields: no property, no method, no static constructor of the examined types runs, and nothing is changed.
    /// It cannot see references from local variables, GC handles, native code and static fields of generic types or of types
    /// with a static constructor, so "not found" does not mean that nothing refers to an object.
    /// </summary>
    internal sealed class ObjectWalk
    {
        private delegate void Reader(object source, int index, object[] into);

        private struct Slot
        {
            public string Name;
            public FieldInfo[] Chain; // the last one is the reference, the others are structs around it
        }

        /// <summary>What to read from the instances of one type.</summary>
        private sealed class Plan
        {
            public string Name;
            public bool Ignored, IsArray, ArrayOfReferences, Compilable;
            public long Size;        // of an instance without its elements
            public int ElementSize;
            public Slot[] Slots;     // of an instance, or of one element of an array of structs
            public int Reads;
            public Reader Read;
            public readonly long[] Count = new long[Groups.Length], Bytes = new long[Groups.Length];
        }

        private struct Node
        {
            public object Source;
            public int Parent, Index;
            public string Field;
            public bool Later;       // expanded at the start of a later round, not when its turn comes
        }

        private sealed class LargeArrays { public int Count; public long Bytes; public int Group; }

        private static readonly string[] Groups = { "outside_scenarios", "current_scenario", "only_in_closed_scenarios" };
        private const int LargeObjectBytes = 85000;
        private const int MaxSteps = 20; // of a path; from both ends
        private const int MaxPathLength = 700;

        private readonly TimeSpan budget;
        private readonly int maxObjects;
        private readonly int compileAfter;
        private readonly Func<Type, string> knownName;
        private readonly Dictionary<object, string> targets = new Dictionary<object, string>(ByReference.Instance);
        private readonly HashSet<object> current = new HashSet<object>(ByReference.Instance);
        private readonly HashSet<object> visited = new HashSet<object>(ByReference.Instance);
        private readonly Dictionary<Type, Plan> plans = new Dictionary<Type, Plan>();
        private readonly Dictionary<Type, Slot[]> structSlots = new Dictionary<Type, Slot[]>();
        private readonly Dictionary<Type, int> sizes = new Dictionary<Type, int>();
        private readonly List<Node> nodes = new List<Node>();
        private readonly List<int> currentNodes = new List<int>(), targetNodes = new List<int>();
        private readonly Dictionary<string, KeyValuePair<int, string>> found = new Dictionary<string, KeyValuePair<int, string>>();
        private readonly Dictionary<string, LargeArrays> largeArrays = new Dictionary<string, LargeArrays>();
        private int group, unreadable, typesNotRead;

        /// <param name="compileAfter">From this many instances of a type on, its fields are read by generated code.</param>
        /// <param name="knownName">A readable name for a type (BVE's own names are scrambled), or null.</param>
        public ObjectWalk(TimeSpan budget, int maxObjects = 12000000, int compileAfter = 300, Func<Type, string> knownName = null)
        {
            this.knownName = knownName ?? (type => null);
            this.budget = budget;
            this.maxObjects = maxObjects;
            this.compileAfter = compileAfter;
        }

        /// <summary>An object that should be gone. Several objects may share a name: the first path to one of them is reported.</summary>
        public void AddTarget(string name, object target) { if (target != null) targets[target] = name; }

        /// <summary>An object of the open scenario: examined after everything else, so that paths which avoid it are preferred.</summary>
        public void AddCurrent(object part) { if (part != null) current.Add(part); }

        public void AddRoot(string name, object root) { if (root != null) Visit(root, -1, name, -1); }

        /// <param name="mayInitialize">Types whose static field initializers may run because reading them is known to be harmless.</param>
        public void AddStaticFields(IEnumerable<Assembly> assemblies, Func<Type, bool> mayInitialize)
        {
            const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Assembly assembly in assemblies)
            {
                if (assembly.IsDynamic) continue;
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch (Exception) { unreadable++; continue; }
                foreach (Type type in types)
                {
                    try
                    {
                        if (type == null) continue;
                        FieldInfo[] fields = type.GetFields(statics).Where(f => !f.IsLiteral && !f.FieldType.IsPrimitive && !f.FieldType.IsPointer && f.FieldType != typeof(string)).ToArray();
                        if (fields.Length == 0) continue;
                        if (type.ContainsGenericParameters || (type.TypeInitializer != null && !mayInitialize(type))) { typesNotRead++; continue; }
                        foreach (FieldInfo field in fields) AddRoot("static " + type.FullName + "." + field.Name, field.GetValue(null));
                    }
                    catch (Exception) { unreadable++; }
                }
            }
        }

        public Dictionary<string, object> Run()
        {
            Stopwatch clock = Stopwatch.StartNew();
            int next = 0;
            bool complete = true;
            var buffer = new object[64];
            for (group = 0; group < Groups.Length && complete; group++)
            {
                if (group > 0) foreach (int i in group == 1 ? currentNodes : targetNodes) Expand(i, ref buffer);
                for (; next < nodes.Count; next++)
                {
                    if ((next & 1023) == 0 && (clock.Elapsed > budget || visited.Count > maxObjects)) { complete = false; break; }
                    if (!nodes[next].Later) Expand(next, ref buffer);
                }
            }
            return Report(clock.Elapsed, complete);
        }

        private void Expand(int node, ref object[] buffer)
        {
            object source = nodes[node].Source;
            Plan plan = plans[source.GetType()];
            if (plan.ArrayOfReferences)
            {
                int i = 0;
                if (source is object[] simple) { for (; i < simple.Length; i++) if (simple[i] != null) Visit(simple[i], node, "", i); }
                else foreach (object element in (Array)source) { if (element != null) Visit(element, node, "", i); i++; }
                return;
            }
            Slot[] slots = plan.Slots;
            if (buffer.Length < slots.Length) buffer = new object[slots.Length];
            int count = plan.IsArray ? ((Array)source).Length : 1;
            if (plan.Compilable && (plan.Reads += count) > compileAfter)
            {
                plan.Read = Compile(source.GetType(), slots);
                plan.Compilable = false;
            }
            if (plan.Read != null)
            {
                for (int i = 0; i < count; i++)
                {
                    plan.Read(source, i, buffer);
                    VisitAll(slots, buffer, node, plan.IsArray ? i : -1);
                }
            }
            else if (plan.IsArray)
            {
                int i = 0;
                foreach (object element in (Array)source) { if (element != null) Reflect(element, slots, buffer, node, i); i++; }
            }
            else Reflect(source, slots, buffer, node, -1);
        }

        private void Reflect(object source, Slot[] slots, object[] buffer, int node, int index)
        {
            for (int s = 0; s < slots.Length; s++)
            {
                object value = source;
                foreach (FieldInfo field in slots[s].Chain)
                {
                    if (value == null) break;
                    // A boxed Nullable<T> is a boxed T or null.
                    if (Nullable.GetUnderlyingType(field.DeclaringType) == null) value = field.GetValue(value);
                }
                buffer[s] = value;
            }
            VisitAll(slots, buffer, node, index);
        }

        private void VisitAll(Slot[] slots, object[] values, int node, int index)
        {
            for (int s = 0; s < slots.Length; s++)
            {
                object value = values[s];
                values[s] = null;
                if (value != null) Visit(value, node, slots[s].Name, index);
            }
        }

        private void Visit(object o, int parent, string field, int index)
        {
            if (!visited.Add(o)) return;
#if NETFRAMEWORK
            if (System.Runtime.Remoting.RemotingServices.IsTransparentProxy(o)) return;
#endif
            Type type = o.GetType();
            if (!plans.TryGetValue(type, out Plan plan)) plans[type] = plan = MakePlan(type);
            if (plan.Ignored) return;

            long bytes = plan.Size;
            if (o is string text) bytes += 2L * text.Length;
            else if (plan.IsArray) bytes += (long)plan.ElementSize * ((Array)o).Length;
            plan.Count[group]++;
            plan.Bytes[group] += bytes;
            var node = new Node { Source = o, Parent = parent, Field = field, Index = index };
            if (bytes >= LargeObjectBytes) CountLarge(node, plan, bytes);

            bool isTarget = targets.TryGetValue(o, out string name);
            if (isTarget)
            {
                bool known = found.TryGetValue(name, out KeyValuePair<int, string> f);
                found[name] = new KeyValuePair<int, string>(f.Key + 1, known ? f.Value : Path(node, false));
            }
            if (!plan.ArrayOfReferences && plan.Slots.Length == 0) return;
            // The open scenario is examined second and the closed ones last, so that each round only counts what is new.
            List<int> later = isTarget && group < 2 ? targetNodes : group < 1 && current.Contains(o) ? currentNodes : null;
            node.Later = later != null;
            later?.Add(nodes.Count);
            nodes.Add(node);
        }

        private void CountLarge(Node node, Plan plan, long bytes)
        {
            string key = Path(node, true) + " (" + plan.Name + ")";
            if (!largeArrays.TryGetValue(key, out LargeArrays sum))
            {
                if (largeArrays.Count >= 20000) return;
                largeArrays[key] = sum = new LargeArrays { Group = group };
            }
            sum.Count++;
            sum.Bytes += bytes;
        }

        /// <param name="general">Without element numbers, so that like places fall together.</param>
        private string Path(Node node, bool general)
        {
            var chain = new List<Node> { node };
            while (chain[chain.Count - 1].Parent >= 0) chain.Add(nodes[chain[chain.Count - 1].Parent]);
            var steps = new List<string>();
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                if (chain.Count > MaxSteps && i == chain.Count - 1 - MaxSteps / 2) { steps.Add("..."); i = MaxSteps / 2 - 1; }
                Node n = chain[i];
                string step = n.Field;
                if (n.Parent >= 0 && !(chain[i + 1].Source is Array)) step = NameOf(chain[i + 1].Source.GetType()) + "." + step;
                if (n.Index >= 0) step = "[" + (general ? "" : n.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "]" + (step.Length > 0 ? "." + step : "");
                if (n.Source is Delegate handler) step += " {" + Handler(handler) + "}";
                steps.Add(step);
            }
            string path = string.Join(" > ", steps);
            return path.Length <= MaxPathLength ? path : path.Substring(0, MaxPathLength / 2) + " ... " + path.Substring(path.Length - MaxPathLength / 2);
        }

        private string Handler(Delegate handler)
        {
            try { return (handler.Method.DeclaringType == null ? "" : NameOf(handler.Method.DeclaringType) + ".") + handler.Method.Name; }
            catch (Exception) { return "?"; }
        }

        private string NameOf(Type type) => plans.TryGetValue(type, out Plan plan) ? plan.Name : MakeName(type);

        private string MakeName(Type type)
        {
            if (type.IsArray) return MakeName(type.GetElementType()) + "[]";
            string known = knownName(type);
            if (known != null) return known;
            string name = type.IsNested && type.DeclaringType != null ? MakeName(type.DeclaringType) + "+" + type.Name : type.Name;
            return type.IsGenericType && !type.IsGenericTypeDefinition && name.IndexOf('`') is int i && i > 0
                ? name.Substring(0, i) + "<" + string.Join(",", type.GetGenericArguments().Select(MakeName)) + ">" : name;
        }

        private Dictionary<string, object> Report(TimeSpan elapsed, bool complete)
        {
            var result = new Dictionary<string, object>
            {
                { "complete", complete }, { "seconds", Math.Round(elapsed.TotalSeconds, 1) }, { "objects", visited.Count },
                { "held", found.OrderBy(f => f.Key, StringComparer.Ordinal).Take(16).Select(f => new Dictionary<string, object> { { "object", f.Key }, { "found", f.Value.Key }, { "path", f.Value.Value } }).ToList() },
                { "not_found", targets.Values.Distinct().Where(t => !found.ContainsKey(t)).OrderBy(t => t, StringComparer.Ordinal).Take(16).ToList() },
            };
            for (int g = 0; g < Groups.Length; g++)
            {
                int i = g;
                List<Plan> used = plans.Values.Where(p => p.Count[i] > 0).ToList();
                result[Groups[g]] = new Dictionary<string, object>
                {
                    { "objects", used.Sum(p => p.Count[i]) }, { "mb_estimated", Mb(used.Sum(p => p.Bytes[i])) },
                    { "largest_types", used.OrderByDescending(p => p.Bytes[i]).Take(8).Select(p => new Dictionary<string, object> { { "type", p.Name }, { "objects", p.Count[i] }, { "mb_estimated", Mb(p.Bytes[i]) } }).ToList() },
                };
            }
            result["large_objects"] = largeArrays.OrderByDescending(a => a.Value.Bytes).Take(10).Select(a => new Dictionary<string, object>
                { { "at", a.Key }, { "in", Groups[a.Value.Group] }, { "objects", a.Value.Count }, { "mb_estimated", Mb(a.Value.Bytes) } }).ToList();
            if (typesNotRead > 0) result["types_with_unread_static_fields"] = typesNotRead;
            if (unreadable > 0) result["unreadable"] = unreadable;
            result["note"] = "Found by reading fields from known starting points. References from local variables, GC handles, native code and some static fields are not visible, "
                + "so not_found does not mean that nothing refers to the object. Sizes are computed from field types."
                + (complete ? "" : " Stopped at the time or object limit: the counts are too low and not_found is not final.");
            return result;
        }

        private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

        private Plan MakePlan(Type type)
        {
            var plan = new Plan { Name = MakeName(type), Slots = new Slot[0], Size = 2 * IntPtr.Size };
            // Reflection's own objects lead to every loaded type.
            if (type.IsCOMObject || typeof(MemberInfo).IsAssignableFrom(type) || typeof(Assembly).IsAssignableFrom(type) || typeof(Module).IsAssignableFrom(type)
                || typeof(AppDomain).IsAssignableFrom(type) || type == typeof(Pointer)) { plan.Ignored = true; return plan; }
            try
            {
                if (type == typeof(string)) plan.Size += 6;
                else if (type.IsArray)
                {
                    Type element = type.GetElementType();
                    plan.IsArray = true;
                    plan.Size += IntPtr.Size;
                    plan.ElementSize = SizeOf(element);
                    plan.ArrayOfReferences = !element.IsValueType && !element.IsPointer;
                    if (element.IsValueType) plan.Slots = SlotsOfStruct(element);
                }
                else if (type.IsValueType) { plan.Size += SizeOf(type); plan.Slots = SlotsOfStruct(type); }
                else
                {
                    var slots = new List<Slot>();
                    foreach (FieldInfo field in Fields(type)) { plan.Size += SizeOf(field.FieldType); Add(slots, field); }
                    plan.Slots = slots.ToArray();
                }
            }
            catch (Exception) { unreadable++; plan.Slots = new Slot[0]; plan.ArrayOfReferences = false; }
            plan.Compilable = plan.Slots.Length > 0 && (!type.IsArray || type == type.GetElementType().MakeArrayType());
            return plan;
        }

        /// <summary>Private fields of base classes are only listed by the base class.</summary>
        private static IEnumerable<FieldInfo> Fields(Type type)
        {
            for (Type t = type; t != null; t = t.BaseType)
                foreach (FieldInfo field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) yield return field;
        }

        private void Add(List<Slot> slots, FieldInfo field)
        {
            Type type = field.FieldType;
            if (type.IsPrimitive || type.IsEnum || type.IsPointer) return;
            if (!type.IsValueType) { slots.Add(new Slot { Name = field.Name, Chain = new[] { field } }); return; }
            foreach (Slot inner in SlotsOfStruct(type))
                slots.Add(new Slot { Name = field.Name + "." + inner.Name, Chain = new[] { field }.Concat(inner.Chain).ToArray() });
        }

        private Slot[] SlotsOfStruct(Type type)
        {
            if (type.IsPrimitive || type.IsEnum) return new Slot[0];
            if (structSlots.TryGetValue(type, out Slot[] known)) return known;
            structSlots[type] = new Slot[0];
            var slots = new List<Slot>();
            foreach (FieldInfo field in Fields(type)) Add(slots, field);
            return structSlots[type] = slots.ToArray();
        }

        private int SizeOf(Type type)
        {
            if (!type.IsValueType || type == typeof(IntPtr) || type == typeof(UIntPtr)) return IntPtr.Size;
            if (type.IsEnum) type = Enum.GetUnderlyingType(type);
            if (type.IsPrimitive) return type == typeof(char) || type == typeof(short) || type == typeof(ushort) ? 2 : type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte) ? 1
                : type == typeof(long) || type == typeof(ulong) || type == typeof(double) ? 8 : 4;
            if (sizes.TryGetValue(type, out int size)) return size;
            sizes[type] = IntPtr.Size;
            int widest = 1, sum = 0;
            foreach (FieldInfo field in Fields(type)) { int s = SizeOf(field.FieldType); sum += s; widest = Math.Max(widest, Math.Min(s, 8)); }
            return sizes[type] = Math.Max(1, (sum + widest - 1) / widest * widest);
        }

        private static Reader Compile(Type type, Slot[] slots)
        {
            try
            {
                var method = new DynamicMethod("BveDevBridge_Walk", null, new[] { typeof(object), typeof(int), typeof(object[]) }, typeof(ObjectWalk).Module, true);
                ILGenerator il = method.GetILGenerator();
                for (int s = 0; s < slots.Length; s++)
                {
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4, s);
                    il.Emit(OpCodes.Ldarg_0);
                    if (type.IsArray)
                    {
                        il.Emit(OpCodes.Castclass, type);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldelema, type.GetElementType());
                    }
                    else il.Emit(type.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, type);
                    FieldInfo[] chain = slots[s].Chain;
                    for (int c = 0; c < chain.Length; c++) il.Emit(c < chain.Length - 1 ? OpCodes.Ldflda : OpCodes.Ldfld, chain[c]);
                    il.Emit(OpCodes.Stelem_Ref);
                }
                il.Emit(OpCodes.Ret);
                return (Reader)method.CreateDelegate(typeof(Reader));
            }
            catch (Exception) { return null; }
        }

        private sealed class ByReference : IEqualityComparer<object>
        {
            public static readonly ByReference Instance = new ByReference();
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }
    }
}
