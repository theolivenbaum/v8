// Port of the PrototypeUsers tests of test/cctest/heap/test-weak-references.cc.
//
// Not ported: PrototypeUsersCompacted (V8Sharp does not compact the lists).
using System.Runtime.CompilerServices;

namespace V8Sharp.Tests.Objects;

public class PrototypeUsersTest : TestWithContext
{
    readonly List<Map> _alive = [];

    WeakReference<Map> NewMap()
    {
        Map map = Map.Create(i_isolate, 0);
        _alive.Add(map);
        return new WeakReference<Map>(map);
    }

    [Fact]
    public void PrototypeUsersBasic()
    {
        var array = new PrototypeUsers();

        // Add some objects into the array.
        int index = array.Add(NewMap());
        Assert.Equal(array.Length, index + 1);
        Assert.Equal(1, index);

        int emptyIndex = index;
        array.MarkSlotEmpty(emptyIndex);
        Assert.Null(array.Get(emptyIndex));

        // Even though we have an empty slot, we still add to the end.
        int lastIndex = index;
        int oldCapacity = array.Capacity;
        while (!array.IsFull)
        {
            index = array.Add(NewMap());
            Assert.Equal(lastIndex + 1, index);
            Assert.Equal(array.Length, index + 1);
            lastIndex = index;
        }

        // The next addition will fill the empty slot.
        Assert.Equal(emptyIndex, array.Add(NewMap()));

        // The next addition will make the array grow again.
        index = array.Add(NewMap());
        Assert.Equal(array.Length, index + 1);
        lastIndex = index;
        Assert.True(array.Capacity > oldCapacity);

        // Make multiple slots empty.
        const int emptyIndex1 = 1, emptyIndex2 = 2;
        array.MarkSlotEmpty(emptyIndex1);
        array.MarkSlotEmpty(emptyIndex2);

        // Fill the array (still adding to the end).
        while (!array.IsFull)
        {
            index = array.Add(NewMap());
            Assert.Equal(lastIndex + 1, index);
            Assert.Equal(array.Length, index + 1);
            lastIndex = index;
        }

        // Make sure we use the empty slots in (reverse) order.
        Assert.Equal(emptyIndex2, array.Add(NewMap()));
        Assert.Equal(emptyIndex1, array.Add(NewMap()));
        GC.KeepAlive(_alive);
    }

    // V8Sharp: the slots of maps that died are found by the rescan of a full array.
    [Fact]
    public void SlotsOfDeadMapsAreReused()
    {
        var array = new PrototypeUsers();
        array.Add(NewMap());
        AddDead(array);
        while (!array.IsFull) array.Add(NewMap());
        int capacity = array.Capacity;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
#if V8SHARP_NATIVE_HEAP
        Ref.CollectAll();
#endif
        Assert.Null(array.Get(2));
        Assert.Equal(2, array.Add(NewMap()));
        Assert.Equal(capacity, array.Capacity);
        GC.KeepAlive(_alive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddDead(PrototypeUsers array) =>
        array.Add(new WeakReference<Map>((Map)RuntimeHelpers.GetUninitializedObject(typeof(Map))));
}
