// JSObject::NewElementsCapacity with V8Sharp's smaller steps for small arrays.
using V8Sharp.Objects;

namespace V8Sharp.Tests.Objects;

public class ElementsCapacityTest
{
    [Fact]
    public void AlwaysGrows()
    {
        uint previous = 0;
        for (uint old = 0; old < 2000; old++)
        {
            uint capacity = JSObject.NewElementsCapacity(old);
            Assert.True(capacity > old);
            Assert.True(capacity >= previous);
            if (old >= 8) Assert.Equal(old + (old >> 1) + 16, capacity);
            previous = capacity;
        }
    }

    [Fact]
    public void SetAndGrowFromEveryLength()
    {
        for (int length = 0; length < 12; length++)
        {
            var array = new FixedArray(length);
            if (length > 0) array.Set(0, JSValue.FromInt(7));
            FixedArray grown = FixedArray.SetAndGrow(array, length, JSValue.FromInt(length + 1));
            Assert.True(grown.Length > length);
            Assert.Equal(length + 1, grown.Get(length).Number);
            if (length > 0) Assert.Equal(7, grown.Get(0).Number);
        }
    }
}
