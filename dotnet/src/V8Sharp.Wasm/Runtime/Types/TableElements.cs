// V8Sharp: the elements of a table, a List<Value> whose storage does not move, so that machine code can read it
// (V8: the dispatch table of the trusted instance data, WasmDispatchTable).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Wacs.Core.Runtime.Types
{
    public sealed class TableElements : IEnumerable<Value>
    {
        Value[] _items;
        long[]? _descriptor;

        public TableElements(int capacity) => _items = Allocate(capacity);

        static Value[] Allocate(int length) => System.GC.AllocateArray<Value>(length, pinned: true);

        public int Count { get; private set; }

        public Value this[int index]
        {
            get => (uint)index < (uint)Count ? _items[index] : throw new ArgumentOutOfRangeException(nameof(index));
            set
            {
                if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
                _items[index] = value;
            }
        }

        public int Capacity
        {
            get => _items.Length;
            set
            {
                // (Readers on other threads see the old storage or the new one, with the same elements.)
                Value[] items = Allocate(value);
                Array.Copy(_items, items, Count);
                _items = items;
                Describe();
            }
        }

        public void Add(Value value)
        {
            if (Count == _items.Length) Capacity = Math.Max(4, Count * 2);
            _items[Count++] = value;
            if (_descriptor is not null) _descriptor[1] = Count;
        }

        /// <summary>The address of the elements and their number, in storage that does not move either.</summary>
        public long[] Descriptor
        {
            get
            {
                if (_descriptor is null) { _descriptor = System.GC.AllocateArray<long>(2, pinned: true); Describe(); }
                return _descriptor;
            }
        }

        void Describe()
        {
            if (_descriptor is null) return;
            _descriptor[0] = Marshal.UnsafeAddrOfPinnedArrayElement(_items, 0);
            _descriptor[1] = Count;
        }

        public IEnumerator<Value> GetEnumerator() { for (int i = 0; i < Count; i++) yield return _items[i]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
