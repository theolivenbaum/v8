// Port of PrototypeUsers (src/objects/prototype-info.h, objects.cc): the maps
// that use a prototype, held weakly, with a free list of the empty slots.
namespace V8Sharp.Objects;

/// <summary>
/// PrototypeUsers and the WeakArrayList it works on. A program that creates
/// many prototypes registers each of them: adding one takes constant
/// amortized time, and the maps can die.
/// </summary>
/// <remarks>
/// Deviation: V8 also compacts the lists of prototypes in old space during a
/// GC (PrototypeUsers::Compact); here the slots of dead maps are only reused.
/// </remarks>
internal sealed class PrototypeUsers
{
    /// <summary>Slot 0 is the head of the free list.</summary>
    public const int kFirstIndex = 1;
    const int kNoEmptySlotsMarker = 0;

    struct Slot
    {
        /// <summary>The user, or null for an empty slot.</summary>
        public WeakReference<Map>? User;
        /// <summary>The next empty slot (V8: a Smi in the slot).</summary>
        public int NextEmpty;
    }

    Slot[] _slots = [];
    int _emptySlotIndex = kNoEmptySlotsMarker;

    public int Length { get; private set; }
    public int Capacity => _slots.Length;
    public bool IsFull => Length == _slots.Length;

    /// <summary>The user in <paramref name="index"/>, or null when the slot is empty or its map died.</summary>
    public Map? Get(int index) => _slots[index].User is { } user && user.TryGetTarget(out Map? map) ? map : null;

    /// <summary>PrototypeUsers::Add: returns the assigned index.</summary>
    public int Add(WeakReference<Map> value)
    {
        if (Length == 0)
        {
            EnsureSpace(kFirstIndex + 1);
            Length = kFirstIndex;
        }
        else if (IsFull)
        {
            // If there are empty slots, use one of them. GCs might have
            // cleared some references: rescan the array for empty slots.
            if (_emptySlotIndex == kNoEmptySlotsMarker) ScanForEmptySlots();
            if (_emptySlotIndex != kNoEmptySlotsMarker)
            {
                int emptySlot = _emptySlotIndex;
                _emptySlotIndex = _slots[emptySlot].NextEmpty;
                _slots[emptySlot] = new Slot { User = value };
                return emptySlot;
            }
            // Array full and no empty slots. Grow the array.
            EnsureSpace(Length + 1);
        }
        int index = Length++;
        _slots[index].User = value;
        return index;
    }

    /// <summary>PrototypeUsers::MarkSlotEmpty: chains the slot in front of the free list.</summary>
    public void MarkSlotEmpty(int index)
    {
        _slots[index] = new Slot { NextEmpty = _emptySlotIndex };
        _emptySlotIndex = index;
    }

    void ScanForEmptySlots()
    {
        for (int i = kFirstIndex; i < Length; i++)
        {
            if (_slots[i].User is { } user && !user.TryGetTarget(out _)) MarkSlotEmpty(i);
        }
    }

    /// <summary>WeakArrayList::EnsureSpace with CapacityForLength.</summary>
    void EnsureSpace(int length)
    {
        if (_slots.Length < length) Array.Resize(ref _slots, length + Math.Max(length / 2, 2));
    }
}
