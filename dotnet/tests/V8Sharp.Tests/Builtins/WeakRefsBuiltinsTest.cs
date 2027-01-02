// Tests of WeakRef and FinalizationRegistry (Builtins.WeakRefs.cs,
// Objects/JSWeakRefs.cs): targets are held by CLR weak references, the kept
// objects of a job are cleared at the microtask checkpoint, and
// Isolate.CollectGarbage (d8's gc()) clears dead targets and posts the
// cleanup task that the embedder runs with Isolate.RunPendingTasks.
using System.Runtime.CompilerServices;

namespace V8Sharp.Tests.Builtins;

public class WeakRefsBuiltinsTest : CoreBuiltinsTest
{
    void EndJob()
    {
        i_isolate.DefaultMicrotaskQueue.PerformCheckpoint(i_isolate);
        ClearStack();
    }

    /// <summary>
    /// Overwrites what earlier calls left on the stack: the frames of a collection come to lie there, and the one
    /// that scans the stack (V8SHARP_NATIVE_HEAP) would find the targets in what they have not written yet.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ClearStack()
    {
        Span<byte> words = stackalloc byte[16 << 10];
        words.Clear();
        GC.KeepAlive(words[^1]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    JSValue NewWeakRefToGarbage() => New("WeakRef", Obj());

    [MethodImpl(MethodImplOptions.NoInlining)]
    void RegisterGarbage(JSValue registry, JSValue holdings, JSValue token = default)
    {
        if (token.IsUndefined) CallMethod(registry, "register", Obj(), holdings);
        else CallMethod(registry, "register", Obj(), holdings, token);
    }

    // Separate frames, so that no stack slot of the test keeps the target alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    bool DerefIsAlive(JSValue weakRef) => !CallMethod(weakRef, "deref").IsUndefined;

    [MethodImpl(MethodImplOptions.NoInlining)]
    int CountAlive(JSValue[] weakRefs)
    {
        int alive = 0;
        foreach (JSValue weakRef in weakRefs) if (DerefIsAlive(weakRef)) alive++;
        return alive;
    }

    [Fact]
    public void WeakRefKeepsTargetDuringJob()
    {
        JSObject target = Obj();
        JSValue weakRef = New("WeakRef", target);
        Assert.Same(target, CallMethod(weakRef, "deref").Object);
        Assert.Equal("[object WeakRef]", S(CallOn("Object.prototype.toString", weakRef)));
        Assert.True(i_isolate.HasKeptObjects);
        EndJob();
        Assert.False(i_isolate.HasKeptObjects);
        GC.KeepAlive(target);
    }

    [Fact]
    public void WeakRefIsClearedAfterGC()
    {
        // (Several: a word that looks like a reference to one of them can be anywhere on a conservatively scanned stack.)
        var weakRefs = new JSValue[10];
        for (int i = 0; i < 10; i++) weakRefs[i] = NewWeakRefToGarbage();
        // Within the job the targets are kept alive.
        i_isolate.CollectGarbage();
        Assert.Equal(10, CountAlive(weakRefs));
        EndJob();
        i_isolate.CollectGarbage();
#if V8SHARP_NATIVE_HEAP
        Assert.InRange(CountAlive(weakRefs), 0, 2);
#else
        Assert.Equal(0, CountAlive(weakRefs));
#endif
    }

    [Fact]
    public void FinalizationRegistryCleanup()
    {
        var cleaned = new List<string>();
        JSValue registry = New("FinalizationRegistry", Fn((_, a) =>
        {
            cleaned.Add(S(a[0]));
            return default;
        }));
        RegisterGarbage(registry, Str("held"));
        EndJob();
        i_isolate.CollectGarbage();
        Assert.Empty(cleaned);
        Assert.True(i_isolate.HasPendingTasks);
        i_isolate.RunPendingTasks();
        Assert.Equal("held", string.Join(",", cleaned));
        Assert.False(i_isolate.HasPendingTasks);
    }

    [Fact]
    public void FinalizationRegistryUnregister()
    {
        var cleaned = new List<string>();
        JSValue registry = New("FinalizationRegistry", Fn((_, a) =>
        {
            cleaned.Add(S(a[0]));
            return default;
        }));
        JSObject token = Obj();
        RegisterGarbage(registry, Str("a"), token);
        RegisterGarbage(registry, Str("b"), token);
        RegisterGarbage(registry, Str("c"));
        Assert.True(CallMethod(registry, "unregister", token).IsTrue);
        Assert.False(CallMethod(registry, "unregister", token).IsTrue);
        EndJob();
        i_isolate.CollectGarbage();
        i_isolate.RunPendingTasks();
        Assert.Equal("c", string.Join(",", cleaned));
        GC.KeepAlive(token);
    }

    [Fact]
    public void Errors()
    {
        Assert.Equal("TypeError: WeakRef: invalid target", Throws(() => New("WeakRef", Num(1))));
        Assert.Equal("TypeError: FinalizationRegistry: cleanup must be callable", Throws(() => New("FinalizationRegistry", Num(1))));
        JSValue registry = New("FinalizationRegistry", Fn((_, _) => default));
        Assert.Equal("TypeError: FinalizationRegistry.prototype.register: invalid target",
            Throws(() => CallMethod(registry, "register", Num(1))));
        JSObject o = Obj();
        Assert.Equal("TypeError: FinalizationRegistry.prototype.register: target and holdings must not be same",
            Throws(() => CallMethod(registry, "register", o, o)));
        Assert.Equal("TypeError: Invalid unregisterToken ('1')", Throws(() => CallMethod(registry, "unregister", Num(1))));
        // Non-registered symbols can be held weakly.
        JSValue symbol = Call("Symbol", Str("s"));
        Assert.Same(symbol.Object, CallMethod(New("WeakRef", symbol), "deref").Object);
        Assert.Equal("TypeError: WeakRef: invalid target", Throws(() => New("WeakRef", Call("Symbol.for", Str("s")))));
    }
}
