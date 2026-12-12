using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Headless;

/// <summary>
/// In-place snapshot/restore of the live game ("memento"), for tree search.
///
/// Snapshot walks every mutable object reachable from the game singletons (and
/// the adapter itself) and records its field values; restore writes those
/// values back into the SAME objects. Object identity never changes, so every
/// reference -- singletons, bound delegates, closures, identity-keyed
/// dictionaries -- stays valid, and objects created after the snapshot simply
/// become unreachable. Random number generators are plain fields and are
/// restored with everything else.
///
/// The walk stops at a boundary: strings, canonical (immutable) models, types,
/// threading/task objects, Godot stubs and loggers are kept as references and
/// never descended into.
/// </summary>
public sealed class Memento
{
    private readonly List<(object Obj, FieldInfo[] Fields, object?[] Values)> _objects = new();
    private readonly List<(Array Arr, Array Copy)> _arrays = new();
    public int ObjectCount => _objects.Count + _arrays.Count;

    private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();
    private static readonly Dictionary<Type, bool> BoundaryCache = new();
    private static PropertyInfo? _isMutable;

    // Fields restore leaves alone (live async plumbing; see Program "restore").
    private static readonly HashSet<string> KeepLive = new()
    {
    };

    public static FieldInfo[] Fields(Type t)
    {
        lock (FieldCache)
        {
            if (FieldCache.TryGetValue(t, out var f)) return f;
            var list = new List<FieldInfo>();
            for (var c = t; c != null && c != typeof(object); c = c.BaseType)
                list.AddRange(c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            f = list.ToArray();
            FieldCache[t] = f;
            return f;
        }
    }

    private static bool BoundaryType(Type t)
    {
        lock (BoundaryCache)
        {
            if (BoundaryCache.TryGetValue(t, out var b)) return b;
            b = ComputeBoundary(t);
            BoundaryCache[t] = b;
            return b;
        }
    }

    private static bool ComputeBoundary(Type t)
    {
        if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)) return true;
        if (typeof(Type).IsAssignableFrom(t) || typeof(MemberInfo).IsAssignableFrom(t)) return true;
        if (typeof(Delegate).IsAssignableFrom(t)) return true;   // closures handled separately
        var ns = t.Namespace ?? "";
        if (t.IsArray) return false;
        if (ns.StartsWith("System"))
        {
            // walk collections and tuples; everything else in System (tasks,
            // threads, wait handles, Random, Lazy...) is a boundary
            if (ns.StartsWith("System.Collections")) return false;
            if (t.IsGenericType)
            {
                var g = t.GetGenericTypeDefinition();
                if (g == typeof(KeyValuePair<,>) || g == typeof(Nullable<>) || g.FullName!.StartsWith("System.ValueTuple") || g.FullName!.StartsWith("System.Tuple"))
                    return false;
            }
            return true;
        }
        if (ns.StartsWith("Godot") || ns.StartsWith("MegaCrit.Sts2.Core.Nodes") || ns.StartsWith("Microsoft")
            || ns.StartsWith("Sentry") || ns.StartsWith("HarmonyLib") || ns.StartsWith("MonoMod"))
            return true;
        var n = t.Name;
        if (n.Contains("Logger") || n == "ModelDb" || n.Contains("SaveManager") || n.Contains("NetGameService")
            || n.Contains("Synchronization") && n.Contains("Context"))
            return true;
        return false;
    }

    private static bool IsCanonicalModel(object o)
    {
        if (o is not AbstractModel) return false;
        _isMutable ??= typeof(AbstractModel).GetProperty("IsMutable", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return _isMutable != null && !(bool)_isMutable.GetValue(o)!;
    }

    private static bool IsClosure(Type t) =>
        t.Name.Contains("<>c") || t.IsDefined(typeof(CompilerGeneratedAttribute), false);

    public static IEnumerable<object> Roots(RunSimulator sim)
    {
        yield return sim;
        yield return RunManager.Instance;
        yield return CombatManager.Instance;
        yield return NetCombatCardDb.Instance;
    }

    /// <summary>Breadth-first walk; visit(obj) for every object inside the boundary, in a stable order.</summary>
    public static void Walk(IEnumerable<object> roots, Action<object> visit)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<object>();
        void Offer(object? o)
        {
            if (o == null) return;
            var t = o.GetType();
            if (o is Delegate d)
            {
                foreach (var inv in d.GetInvocationList())
                    if (inv.Target != null && IsClosure(inv.Target.GetType())) Offer(inv.Target);
                    else if (inv.Target != null && !BoundaryType(inv.Target.GetType())) Offer(inv.Target);
                return;
            }
            if (BoundaryType(t) && !IsClosure(t)) return;
            if (IsCanonicalModel(o)) return;
            if (seen.Add(o)) queue.Enqueue(o);
        }
        void ScanValue(object? v)
        {
            if (v == null) return;
            var t = v.GetType();
            if (t.IsValueType)
            {
                if (t.IsPrimitive || t.IsEnum || BoundaryType(t)) return;
                foreach (var f in Fields(t)) ScanValue(f.GetValue(v));   // struct: look inside for references
                return;
            }
            Offer(v);
        }
        foreach (var r in roots) Offer(r);
        while (queue.Count > 0)
        {
            var o = queue.Dequeue();
            visit(o);
            if (o is Array a)
            {
                var et = a.GetType().GetElementType()!;
                if (et.IsPrimitive || et.IsEnum || et == typeof(string)) continue;
                foreach (var e in a) ScanValue(e);
                continue;
            }
            foreach (var f in Fields(o.GetType())) ScanValue(f.GetValue(o));
        }
    }

    public static Memento Take(RunSimulator sim)
    {
        var m = new Memento();
        Walk(Roots(sim), o =>
        {
            if (o is Array a) { m._arrays.Add((a, (Array)a.Clone())); return; }
            var fs = Fields(o.GetType());
            var vals = new object?[fs.Length];
            for (var i = 0; i < fs.Length; i++) vals[i] = fs[i].GetValue(o);
            m._objects.Add((o, fs, vals));
        });
        return m;
    }

    public void Restore()
    {
        foreach (var (arr, copy) in _arrays)
            Array.Copy(copy, arr, Math.Min(copy.Length, arr.Length));
        foreach (var (obj, fs, vals) in _objects)
            for (var i = 0; i < fs.Length; i++)
            {
                var f = fs[i];
                if (KeepLive.Contains(f.DeclaringType!.Name + "." + f.Name)) continue;
                f.SetValue(obj, vals[i]);
            }
    }

    // ---- turn loop ---------------------------------------------------------
    // At a player decision the game's turn loop (CombatManager.StartCombatInternal)
    // is suspended in AwaitTurnEndAndSwitchSides on the turn state's
    // EndTurnSignalSource. A restore puts the fields back but cannot rewind that
    // async frame (it may have moved on to a later turn), so every restore gives
    // the turn state fresh signal sources -- orphaning whatever frame was waiting
    // -- and starts a replica of the loop's tail on the game's own methods:
    //   f = await AwaitTurnEndAndSwitchSides(ts)
    //   while (ts.IsLive)
    //     if player side: await StartTurn(ts); f = await AwaitTurnEndAndSwitchSides(ts)
    //     else:           await StartTurn(ts, f); f = null
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly FieldInfo TurnStateField = typeof(CombatManager).GetField("_turnState", Any)!;
    private static readonly FieldInfo TurnLoopTaskField = typeof(CombatManager).GetField("_turnLoopTask", Any)!;
    private static readonly MethodInfo AwaitTurnEnd = typeof(CombatManager).GetMethod("AwaitTurnEndAndSwitchSides", Any)!;
    private static readonly MethodInfo StartTurnM = typeof(CombatManager).GetMethod("StartTurn", Any)!;

    public static bool RestartTurnLoop()
    {
        var cm = CombatManager.Instance;
        var ts = TurnStateField.GetValue(cm);
        if (ts == null) return false;
        var tt = ts.GetType();
        if (!(bool)tt.GetProperty("IsInProgress", Any)!.GetValue(ts)!) return false;
        // a combat that ended in a rollout cancelled this token; a live combat needs a live one
        var ctsField = tt.GetField("_cts", Any)!;
        if (((CancellationTokenSource)ctsField.GetValue(ts)!).IsCancellationRequested)
            ctsField.SetValue(ts, new CancellationTokenSource());
        var endProp = tt.GetProperty("EndTurnSignalSource", Any)!;
        var beginProp = tt.GetProperty("BeginEnemyTurnSignalSource", Any)!;
        endProp.SetValue(ts, Activator.CreateInstance(endProp.PropertyType));
        beginProp.SetValue(ts, Activator.CreateInstance(beginProp.PropertyType));
        TurnLoopTaskField.SetValue(cm, ReplicaLoop(cm, ts));
        return true;
    }

    private static async Task ReplicaLoop(CombatManager cm, object ts)
    {
        var tt = ts.GetType();
        var isLive = tt.GetProperty("IsLive", Any)!;
        var state = tt.GetProperty("State", Any)!;
        async Task<object?> AwaitEnd()
        {
            var t = (Task)AwaitTurnEnd.Invoke(cm, new[] { ts })!;
            await t;
            return t.GetType().GetProperty("Result")!.GetValue(t);
        }
        var f = await AwaitEnd();
        while ((bool)isLive.GetValue(ts)!)
        {
            var side = ((CombatState)state.GetValue(ts)!).CurrentSide;
            if (side == CombatSide.Player)
            {
                await (Task)StartTurnM.Invoke(cm, new object?[] { ts, null })!;
                f = await AwaitEnd();
            }
            else
            {
                await (Task)StartTurnM.Invoke(cm, new object?[] { ts, f })!;
                f = null;
            }
        }
    }

    /// <summary>Type census of the reachable graph, most frequent first.</summary>
    public static Dictionary<string, object?> Census(RunSimulator sim, int top = 40)
    {
        var counts = new Dictionary<string, int>();
        var n = 0;
        Walk(Roots(sim), o =>
        {
            n++;
            var name = o.GetType().FullName ?? o.GetType().Name;
            counts[name] = counts.GetValueOrDefault(name) + 1;
        });
        return new Dictionary<string, object?>
        {
            ["type"] = "census",
            ["objects"] = n,
            ["types"] = counts.Count,
            ["top"] = counts.OrderByDescending(kv => kv.Value).Take(top).Select(kv => $"{kv.Value} {kv.Key}").ToList(),
        };
    }

    /// <summary>Structural hash: every primitive field in walk order, references as walk ordinals.</summary>
    public static string Hash(RunSimulator sim)
    {
        var ordinal = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        var order = new List<object>();
        Walk(Roots(sim), o => { ordinal[o] = order.Count; order.Add(o); });
        var h = new HashCode();
        var sb = 0L;
        void Mix(object? v)
        {
            switch (v)
            {
                case null: h.Add(0); break;
                case string s: h.Add(s.GetHashCode(StringComparison.Ordinal) ^ s.Length); h.Add(StableString(s)); break;
                case float f: h.Add(BitConverter.SingleToInt32Bits(f)); break;
                case double d: h.Add(BitConverter.DoubleToInt64Bits(d)); break;
                case Enum e: h.Add(Convert.ToInt64(e)); break;
                case bool b: h.Add(b); break;
                case decimal m: h.Add(m); break;
                case Delegate dg: h.Add(StableString(dg.Method.Name)); break;
                default:
                    var t = v.GetType();
                    if (t.IsPrimitive) { h.Add(Convert.ToInt64(v is ulong u ? (long)u : v)); break; }
                    if (t.IsValueType) { foreach (var f in Fields(t)) Mix(f.GetValue(v)); break; }
                    if (ordinal.TryGetValue(v, out var id)) h.Add(id);
                    else h.Add(StableString(t.FullName ?? t.Name));   // boundary object: its type only
                    break;
            }
            sb++;
        }
        foreach (var o in order)
        {
            if (o is Array a) { foreach (var e in a) Mix(e); continue; }
            foreach (var f in Fields(o.GetType())) Mix(f.GetValue(o));
        }
        return $"{(uint)h.ToHashCode():x8}/{order.Count}/{sb}";
    }

    private static int StableString(string s)
    {
        unchecked
        {
            var x = (int)2166136261;
            foreach (var c in s) x = (x ^ c) * 16777619;
            return x;
        }
    }
}
