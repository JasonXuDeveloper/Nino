using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Nino.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

#nullable disable
namespace Nino.UnitTests;

[NinoType(format: NinoFormat.VersionTolerant)]
public class ObservableBatchModel
{
    [ThreadStatic] internal static Action Constructing;
    public int Id;

    public ObservableBatchModel() => Constructing?.Invoke();
}

[NinoType(format: NinoFormat.VersionTolerant)]
public sealed class ObservableBatchSubtype : ObservableBatchModel
{
    public string Name;
}

/// <summary>
/// Paths that skip the general code for some element and collection types: [NinoType] struct elements through their
/// generated formatter, SortedDictionary, SortedList and ConcurrentDictionary through their own calls, and small
/// blocks copied inline. The bytes and the results must be those of the general path.
/// Each family is tested in its own class (ArrayFastPathTests, BlockFastPathTests, SortedListFastPathTests, ...),
/// so they run in parallel; this one checks that the runtime layouts behind them are recognized.
/// </summary>
[TestClass]
public class CollectionFastPathTests
{
    private sealed class Counting : System.Collections.ObjectModel.Collection<int>
    {
        public int Inserted;

        protected override void InsertItem(int index, int item)
        {
            Inserted++;
            base.InsertItem(index, item);
        }
    }

    private sealed class ObservableWithOverrides : ObservableCollection<int>
    {
        public int Inserted;

        protected override void InsertItem(int index, int item)
        {
            Inserted++;
            base.InsertItem(index, item);
        }
    }

    private static bool BatchesObservable<T>()
    {
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        return Core.Internal.CollectionViews.ObservableEvents<T>.Usable;
#else
        return false;
#endif
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(7)]
    public void ObservableReuseWithoutSubscribersKeepsTheInstance(int count)
    {
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported &&
            Core.Internal.CollectionViews.ObservableCollection)
            Assert.IsTrue(Core.Internal.CollectionViews.ObservableEvents<int>.Usable);
#endif
        int[] items = Enumerable.Range(10, count).ToArray();
        var value = new ObservableCollection<int> { 1, 2, 3, 4 };
        var original = value;
        var bytes = NinoSerializer.Serialize(new ObservableCollection<int>(items));
        NinoDeserializer.Deserialize(bytes, ref value);
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(items, value);

        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref value));
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(items, value);

        NinoDeserializer.Deserialize(NinoSerializer.Serialize((ObservableCollection<int>)null), ref value);
        Assert.IsNull(value);
        CollectionAssert.AreEqual(items, original);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ObservableReusePreservesEitherSubscribedEvent(bool collectionEvent)
    {
        var value = new ObservableCollection<int> { 1, 2, 3 };
        var original = value;
        var notifications = new List<string>();
        if (collectionEvent)
            value.CollectionChanged += (_, args) => notifications.Add(args.Action.ToString());
        else
            ((INotifyPropertyChanged)value).PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ObservableCollection<int> { 8, 9 }), ref value);
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(new[] { 8, 9 }, value);
        var expected = collectionEvent
            ? (BatchesObservable<int>() ? new[] { "Reset" } : new[] { "Reset", "Add", "Add" })
            : (BatchesObservable<int>() ? new[] { "Count", "Item[]" } : new[] { "Count", "Item[]", "Count", "Item[]", "Count", "Item[]" });
        CollectionAssert.AreEqual(expected, notifications);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    [DataRow(4)]
    [DataRow(7)]
    public void ObservableBatchNotifiesInOrderWithTheCompletedContents(int count)
    {
        if (!BatchesObservable<int>())
            return;

        var value = new ObservableCollection<int> { 1, 2, 3, 4 };
        var original = value;
        var expected = Enumerable.Range(10, count).ToArray();
        var events = new List<string>();
        ((INotifyPropertyChanged)value).PropertyChanged += (sender, args) =>
        {
            Assert.AreSame(original, sender);
            events.Add(args.PropertyName);
            CollectionAssert.AreEqual(expected, original);
        };
        value.CollectionChanged += (sender, args) =>
        {
            Assert.AreSame(original, sender);
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.IsNull(args.NewItems);
            Assert.IsNull(args.OldItems);
            Assert.AreEqual(-1, args.NewStartingIndex);
            Assert.AreEqual(-1, args.OldStartingIndex);
            events.Add("Reset");
            CollectionAssert.AreEqual(expected, original);
        };

        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ObservableCollection<int>(expected)), ref value);
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(new[] { "Count", "Item[]", "Reset" }, events);

        events.Clear();
        NinoDeserializer.Deserialize(NinoSerializer.Serialize((ObservableCollection<int>)null), ref value);
        Assert.IsNull(value);
        CollectionAssert.AreEqual(expected, original);
        Assert.AreEqual(0, events.Count);
    }

    [TestMethod]
    public void ObservableBatchNotifiesOfTheSameRejectedReadAsAList()
    {
        if (!BatchesObservable<string>())
            return;

        var original = new ObservableCollection<string> { "old first", "old second" };
        var value = original;
        var list = original.ToList();
        var events = new List<string>();
        byte[] payload = NinoSerializer.Serialize(new List<string> { "new first", "new second" });
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(payload.AsSpan(0, payload.Length - 1), ref list));
        Assert.AreEqual("new first", list[0]);
        ((INotifyPropertyChanged)original).PropertyChanged += (_, args) =>
        {
            CollectionAssert.AreEqual(list, original);
            events.Add(args.PropertyName);
        };
        original.CollectionChanged += (_, args) =>
        {
            CollectionAssert.AreEqual(list, original);
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            events.Add("Reset");
        };

        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize(payload.AsSpan(0, 2), ref value));
        Assert.AreEqual(0, events.Count);
        CollectionAssert.AreEqual(new[] { "old first", "old second" }, original);
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(payload.AsSpan(0, payload.Length - 1), ref value));
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(new[] { "Count", "Item[]", "Reset" }, events);
    }

    [TestMethod]
    public void ObservableRefillRejectsAReentrantReadBeforeEditing()
    {
        var value = new ObservableCollection<int> { 1 };
        var original = value;
        var bytes = NinoSerializer.Serialize(new ObservableCollection<int> { 8, 9 });
        var nested = NinoSerializer.Serialize(new ObservableCollection<int> { 42 });
        bool batch = BatchesObservable<int>();
        int rejected = 0;
        bool tryingAgain = false;
        void TryReadAgain()
        {
            if (tryingAgain)
                return;
            tryingAgain = true;
            var before = original.ToArray();
            var same = original;
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoDeserializer.Deserialize(nested, ref same));
            Assert.AreSame(original, same);
            CollectionAssert.AreEqual(before, original);
            rejected++;
            tryingAgain = false;
        }

        ((INotifyPropertyChanged)original).PropertyChanged += (_, _) =>
        {
            if (batch)
                TryReadAgain();
        };
        original.CollectionChanged += (_, _) => TryReadAgain();
        original.CollectionChanged += (_, _) => { };
        NinoDeserializer.Deserialize(bytes, ref value);
        Assert.AreEqual(3, rejected);
        CollectionAssert.AreEqual(new[] { 8, 9 }, original);
    }

    [TestMethod]
    public void ReadOnlyObservableViewSeesTheCompletedBatch()
    {
        if (!BatchesObservable<int>())
            return;

        var value = new ObservableCollection<int> { 1 };
        var view = new ReadOnlyObservableCollection<int>(value);
        var expected = new[] { 8, 9 };
        var events = new List<string>();
        ((INotifyPropertyChanged)view).PropertyChanged += (sender, args) =>
        {
            Assert.AreSame(view, sender);
            CollectionAssert.AreEqual(expected, view.ToArray());
            events.Add(args.PropertyName);
        };
        ((INotifyCollectionChanged)view).CollectionChanged += (sender, args) =>
        {
            Assert.AreSame(view, sender);
            CollectionAssert.AreEqual(expected, view.ToArray());
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            events.Add("Reset");
        };
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new ObservableCollection<int>(expected)), ref value);
        CollectionAssert.AreEqual(new[] { "Count", "Item[]", "Reset" }, events);
    }

    [TestMethod]
    public void ObservableRefillsInABaseTypedSlot()
    {
        if (!BatchesObservable<int>())
            return;

        var original = new ObservableCollection<int> { 1 };
        Collection<int> value = original;
        var actions = new List<NotifyCollectionChangedAction>();
        original.CollectionChanged += (_, args) => actions.Add(args.Action);
        NinoDeserializer.Deserialize(NinoSerializer.Serialize(new Collection<int> { 8, 9 }), ref value);
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(new[] { 8, 9 }, value);
        CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Reset }, actions);
    }

    [TestMethod]
    [DoNotParallelize]
    public void ObservableBatchChecksReentrancyBeforeInvokingARecycler()
    {
        if (!BatchesObservable<int>())
            return;

        var value = new ObservableCollection<int> { 1 };
        var bytes = NinoSerializer.Serialize(new ObservableCollection<int> { 8, 9 });
        var recycled = new List<int>();
        bool attempting = false;
        value.CollectionChanged += (_, _) =>
        {
            if (attempting)
                return;
            attempting = true;
            var same = value;
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoDeserializer.Deserialize(bytes, ref same));
            Assert.AreEqual(0, recycled.Count);
            CollectionAssert.AreEqual(new[] { 1, 2 }, value);
        };
        value.CollectionChanged += (_, _) => { };

        NinoSettings.SetRecycler<int>(recycled.Add);
        try { value.Add(2); }
        finally { NinoSettings.SetRecycler<int>(null); }
        Assert.IsTrue(attempting);
    }

    [TestMethod]
    public void ObservableReuseReadsStringsThroughTheExistingList()
    {
        string kept = new string('a', 8);
        var value = new ObservableCollection<string> { kept, "before" };
        var original = value;
        byte[] bytes = NinoSerializer.Serialize(new ObservableCollection<string> { "aaaaaaaa", null, "after" });
        NinoDeserializer.Deserialize(bytes, ref value);
        Assert.AreSame(original, value);
        CollectionAssert.AreEqual(new[] { "aaaaaaaa", null, "after" }, value);
#if NET8_0_OR_GREATER && !NINO_CORE_NETSTANDARD
        if (Core.Internal.CollectionViews.ObservableEvents<string>.Usable)
            Assert.AreSame(kept, value[0]);
#endif
    }

    private struct SubscribingFormatter : INinoFormatter<int>
    {
        [ThreadStatic]
        internal static Action Subscribe;

        public void Serialize(int value, ref Writer writer) => writer.WriteValue(value);

        public void Deserialize(ref Reader reader, ref int value)
        {
            var subscribe = Subscribe;
            Subscribe = null;
            subscribe?.Invoke();
            value = reader.Read<int>();
        }
    }

    [TestMethod]
    public void ObservableReusePreservesSubscriptionsAddedByAnElementFormatter()
    {
        var original = new ObservableCollection<int> { 1 };
        var value = original;
        var oldNotifications = new List<NotifyCollectionChangedAction>();
        var newItems = new List<int>();
        NotifyCollectionChangedEventHandler previous = (_, args) => oldNotifications.Add(args.Action);
        original.CollectionChanged += previous;
        SubscribingFormatter.Subscribe = () =>
        {
            original.CollectionChanged -= previous;
            original.CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Reset)
                    newItems.AddRange(original);
                else
                    newItems.Add((int)args.NewItems[0]);
            };
        };
        try
        {
            var reader = new Reader(NinoSerializer.Serialize(new List<int> { 8, 9 }));
            default(CollectionFormatter<ObservableCollection<int>, int, SubscribingFormatter>)
                .Deserialize(ref reader, ref value);
            Assert.AreSame(original, value);
            CollectionAssert.AreEqual(new[] { 8, 9 }, value);
            if (BatchesObservable<int>())
                Assert.AreEqual(0, oldNotifications.Count);
            else
                CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Reset }, oldNotifications);
            CollectionAssert.AreEqual(new[] { 8, 9 }, newItems);
        }
        finally
        {
            SubscribingFormatter.Subscribe = null;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public void ObservableClassRefillReusesExistingElementsAndRecyclesTheTail(int count)
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var first = new ObservableBatchModel { Id = 1 };
        var second = new ObservableBatchModel { Id = 2 };
        var value = new ObservableCollection<ObservableBatchModel> { first, second };
        var original = value;
        var expected = Enumerable.Range(8, count).ToArray();
        byte[] bytes = NinoSerializer.Serialize(new ObservableCollection<ObservableBatchModel>(
            expected.Select(id => new ObservableBatchModel { Id = id })));
        int notifications = 0;
        void Observe(object _, NotifyCollectionChangedEventArgs args)
        {
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.AreSame(first, original[0]);
            if (count > 1)
                Assert.AreSame(second, original[1]);
            CollectionAssert.AreEqual(expected, original.Select(item => item.Id).ToArray());
            notifications++;
        }
        original.CollectionChanged += Observe;
        original.CollectionChanged += Observe;

        var recycled = new List<ObservableBatchModel>();
        NinoSettings.SetRecycler<ObservableBatchModel>(recycled.Add);
        try
        {
            NinoDeserializer.Deserialize(bytes, ref value);
            Assert.AreSame(original, value);
            Assert.AreEqual(2, notifications);
            CollectionAssert.AreEqual(count == 1 ? new[] { second } : Array.Empty<ObservableBatchModel>(), recycled);
        }
        finally
        {
            NinoSettings.SetRecycler<ObservableBatchModel>(null);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void NullObservableClassReadLetsTheCollectionRecyclerClearIt()
    {
        var original = new ObservableCollection<ObservableBatchModel> { new() { Id = 1 } };
        var value = original;
        var actions = new List<NotifyCollectionChangedAction>();
        original.CollectionChanged += (_, args) => actions.Add(args.Action);
        NinoSettings.SetRecycler<ObservableCollection<ObservableBatchModel>>(collection => collection.Clear());
        try
        {
            NinoDeserializer.Deserialize(NinoSerializer.Serialize((ObservableCollection<ObservableBatchModel>)null), ref value);
            Assert.IsNull(value);
            Assert.AreEqual(0, original.Count);
            CollectionAssert.AreEqual(new[] { NotifyCollectionChangedAction.Reset }, actions);
        }
        finally
        {
            NinoSettings.SetRecycler<ObservableCollection<ObservableBatchModel>>(null);
        }
    }

    [TestMethod]
    public void RejectedObservableClassRefillNotifiesOfThePartialList()
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var first = new ObservableBatchModel { Id = 1 };
        var value = new ObservableCollection<ObservableBatchModel> { first, new() { Id = 2 } };
        var bytes = NinoSerializer.Serialize(new List<ObservableBatchModel> { new() { Id = 8 }, new() { Id = 9 } });
        var control = new List<ObservableBatchModel> { new() { Id = 1 }, new() { Id = 2 } };
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref control));
        int notifications = 0;
        value.CollectionChanged += (_, args) =>
        {
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.AreSame(first, value[0]);
            CollectionAssert.AreEqual(control.Select(item => item.Id).ToArray(), value.Select(item => item.Id).ToArray());
            notifications++;
        };
        value.CollectionChanged += (_, _) => { };
        Assert.ThrowsExactly<NinoDataException>(() =>
            NinoDeserializer.Deserialize(bytes.AsSpan(0, bytes.Length - 1), ref value));
        Assert.AreEqual(1, notifications);
        Assert.AreEqual(8, first.Id);
    }

    [TestMethod]
    public void ObservableClassConstructorCanSubscribeDuringRefill()
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var value = new ObservableCollection<ObservableBatchModel> { new() { Id = 1 } };
        var bytes = NinoSerializer.Serialize(new List<ObservableBatchModel> { new() { Id = 8 }, new() { Id = 9 } });
        int notifications = 0;
        ObservableBatchModel.Constructing = () => value.CollectionChanged += (_, args) =>
        {
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            CollectionAssert.AreEqual(new[] { 8, 9 }, value.Select(item => item.Id).ToArray());
            notifications++;
        };
        try
        {
            NinoDeserializer.Deserialize(bytes, ref value);
            Assert.AreEqual(1, notifications);
        }
        finally
        {
            ObservableBatchModel.Constructing = null;
        }
    }

    [TestMethod]
    public void ObservableClassRefillNotifiesBeforeAConstructorExceptionEscapes()
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var first = new ObservableBatchModel { Id = 1 };
        var value = new ObservableCollection<ObservableBatchModel> { first };
        var bytes = NinoSerializer.Serialize(new List<ObservableBatchModel> { new() { Id = 8 }, new() { Id = 9 } });
        int notifications = 0;
        value.CollectionChanged += (_, args) =>
        {
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.AreSame(first, value[0]);
            Assert.AreEqual(8, first.Id);
            Assert.IsNull(value[1]);
            notifications++;
        };
        value.CollectionChanged += (_, _) => { };
        var failure = new ApplicationException("constructor failed");
        ObservableBatchModel.Constructing = () => throw failure;
        try
        {
            Assert.AreSame(failure, Assert.ThrowsExactly<ApplicationException>(() => NinoDeserializer.Deserialize(bytes, ref value)));
            Assert.AreEqual(1, notifications);
        }
        finally
        {
            ObservableBatchModel.Constructing = null;
        }
    }

    [TestMethod]
    public void ObservableClassConstructorCannotEditTheCollectionDuringRefill()
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var first = new ObservableBatchModel { Id = 1 };
        var extra = new ObservableBatchModel { Id = 77 };
        var value = new ObservableCollection<ObservableBatchModel> { first };
        var bytes = NinoSerializer.Serialize(new List<ObservableBatchModel> { new() { Id = 8 }, new() { Id = 9 } });
        ObservableBatchModel.Constructing = () => value.Add(extra);
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => NinoDeserializer.Deserialize(bytes, ref value));
            CollectionAssert.AreEqual(new ObservableBatchModel[] { first, null }, value);
            Assert.AreEqual(8, first.Id);
        }
        finally
        {
            ObservableBatchModel.Constructing = null;
        }

        value.Add(extra);
        CollectionAssert.AreEqual(new ObservableBatchModel[] { first, null, extra }, value);
    }

    [TestMethod]
    public void ObservablePolymorphicRefillReusesOnlyTheMatchingSubtype()
    {
        if (!BatchesObservable<ObservableBatchModel>())
            return;

        var matching = new ObservableBatchSubtype { Id = 1, Name = "old" };
        var replacing = new ObservableBatchModel { Id = 2 };
        var value = new ObservableCollection<ObservableBatchModel> { matching, replacing };
        var bytes = NinoSerializer.Serialize(new List<ObservableBatchModel>
        {
            new ObservableBatchSubtype { Id = 8, Name = "first" }, new ObservableBatchSubtype { Id = 9, Name = "second" }
        });
        int notifications = 0;
        value.CollectionChanged += (_, args) =>
        {
            Assert.AreEqual(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.AreSame(matching, value[0]);
            Assert.AreEqual("first", matching.Name);
            Assert.AreNotSame(replacing, value[1]);
            Assert.AreEqual("second", ((ObservableBatchSubtype)value[1]).Name);
            notifications++;
        };
        NinoDeserializer.Deserialize(bytes, ref value);
        Assert.AreEqual(1, notifications);
    }

    [TestMethod]
    public void CollectionReuseCallsOverridesInBaseTypedSlots()
    {
        byte[] bytes = NinoSerializer.Serialize(new List<int> { 8, 9 });
        var derived = new ObservableWithOverrides();
        ObservableCollection<int> observable = derived;
        NinoDeserializer.Deserialize(bytes, ref observable);
        Assert.AreSame(derived, observable);
        Assert.AreEqual(2, derived.Inserted);

        Collection<int> collection = derived;
        NinoDeserializer.Deserialize(bytes, ref collection);
        Assert.AreSame(derived, collection);
        Assert.AreEqual(4, derived.Inserted);
        CollectionAssert.AreEqual(new[] { 8, 9 }, collection);
    }

    /// <summary>
    /// A <c>Collection&lt;T&gt;</c> is written and read through the list it wraps, as a list is: the bytes of the
    /// list, a new one made around the list read, an existing one refilled in place (its list kept); one around
    /// another <c>IList</c> and a subclass go through their own members, which a subclass may override.
    /// </summary>
    [TestMethod]
    public void CollectionGoesThroughItsList()
    {
        void Each<T>(T[] items)
        {
            var list = items.ToList();
            var collection = new System.Collections.ObjectModel.Collection<T>(list);
            byte[] bytes = NinoSerializer.Serialize(collection);
            CollectionAssert.AreEqual(NinoSerializer.Serialize(list), bytes, typeof(T).Name);
            CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(new System.Collections.ObjectModel.Collection<T>(items)),
                "around an array");
            CollectionAssert.AreEqual(bytes,
                NinoSerializer.Serialize(new System.Collections.ObjectModel.ObservableCollection<T>(items)), "a subclass");

            CollectionAssert.AreEqual(items, NinoDeserializer.Deserialize<System.Collections.ObjectModel.Collection<T>>(bytes));
            // Into an existing one, longer and shorter: the same instance around the same list.
            foreach (int extra in new[] { 3, -1 })
            {
                var inner = items.Concat(items).Take(Math.Max(0, items.Length + extra)).ToList();
                var into = new System.Collections.ObjectModel.Collection<T>(inner);
                var same = into;
                NinoDeserializer.Deserialize(bytes, ref into);
                Assert.AreSame(same, into);
                CollectionAssert.AreEqual(items, into);
                CollectionAssert.AreEqual(items, inner);
            }

            // Around a list that is no List<T>: through Add.
            var linked = new System.Collections.ObjectModel.Collection<T>(new ListWrapper<T>());
            NinoDeserializer.Deserialize(bytes, ref linked);
            CollectionAssert.AreEqual(items, linked);
        }

        Each(Enumerable.Range(0, 300).ToArray());
        Each(Enumerable.Range(0, 300).Select(i => i % 4 == 0 ? (int?)null : i).ToArray());
        Each(Enumerable.Range(0, 70).Select(i => i % 5 == 0 ? null : "s" + i).ToArray());
        Each(Array.Empty<long>());

        System.Collections.ObjectModel.Collection<int> none = null;
        byte[] nothing = NinoSerializer.Serialize(none);
        Assert.IsNull(NinoDeserializer.Deserialize<System.Collections.ObjectModel.Collection<int>>(nothing));
        var existing = new System.Collections.ObjectModel.Collection<int> { 1 };
        NinoDeserializer.Deserialize(nothing, ref existing);
        Assert.IsNull(existing);

        // A subclass is filled through its own InsertItem.
        byte[] five = NinoSerializer.Serialize(new List<int> { 1, 2, 3, 4, 5 });
        var counting = NinoDeserializer.Deserialize<Counting>(five);
        Assert.AreEqual(5, counting.Inserted);
        CollectionAssert.AreEqual(new[] { 1, 2, 3, 4, 5 }, counting);
    }

    /// <summary>An IList that is no List&lt;T&gt;, for a Collection around one.</summary>
    private sealed class ListWrapper<T> : IList<T>
    {
        private readonly List<T> _items = new();
        public T this[int index] { get => _items[index]; set => _items[index] = value; }
        public int Count => _items.Count;
        public bool IsReadOnly => false;
        public void Add(T item) => _items.Add(item);
        public void Clear() => _items.Clear();
        public bool Contains(T item) => _items.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
        public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _items.GetEnumerator();
        public int IndexOf(T item) => _items.IndexOf(item);
        public void Insert(int index, T item) => _items.Insert(index, item);
        public bool Remove(T item) => _items.Remove(item);
        public void RemoveAt(int index) => _items.RemoveAt(index);
    }

    /// <summary>
    /// A <c>HashSet</c> of raw <c>T?</c> is written out of its entries and read into them where a slot is its value's
    /// memory: the bytes of the array of its elements in enumeration order, with stale memory in a slot's padding
    /// and absent value cleared; a set with a removed element, and slots that do not tile a vector (12 and 24
    /// bytes), go through a copy and write the same bytes.
    /// </summary>
    [TestMethod]
    public void SetsOfNullablesGoThroughTheirEntries()
    {
        void Each<T>(Func<int, T> make) where T : struct
        {
            foreach (int count in new[] { 1, 2, 9, 70, 1000 })
            {
                var set = new HashSet<T?>(Enumerable.Range(0, count).Select(i => i % 7 == 3 ? (T?)null : make(i)));
                byte[] bytes = NinoSerializer.Serialize(set);
                CollectionAssert.AreEqual(NinoSerializer.Serialize(set.ToArray()), bytes, $"{typeof(T).Name} {count}");
                var read = NinoDeserializer.Deserialize<HashSet<T?>>(bytes);
                Assert.IsTrue(set.SetEquals(read) && read.Count == set.Count);
                CollectionAssert.AreEqual(bytes, NinoSerializer.Serialize(read), "read back and written");
                var into = new HashSet<T?> { make(-5) };
                NinoDeserializer.Deserialize(bytes, ref into);
                Assert.IsTrue(set.SetEquals(into));

                // A free entry: no longer its first Count entries.
                set.Remove(set.First());
                CollectionAssert.AreEqual(NinoSerializer.Serialize(set.ToArray()), NinoSerializer.Serialize(set));
            }
        }

        Each(i => i * 3 - 1);
        Each(i => (long)i << 33);
        Each(i => (short)i);
        Each(i => (byte)i);
        Each(i => i + 0.5m);
        Each(i => (i, (long)i));
        Each(i => new DateTime(2020, 1, 1).AddHours(i));

        // A repeated element and a presence byte other than 0 or 1 are invalid data.
        byte[] twice = NinoSerializer.Serialize(new int?[] { 4, 4 });
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<int?>>(twice));
        byte[] bad = NinoSerializer.Serialize(new int?[] { 4, 5 });
        bad[4] = 2;
        Assert.ThrowsExactly<NinoDataException>(() => NinoDeserializer.Deserialize<HashSet<int?>>(bad));
    }

    [TestMethod]
    public void CollectionLayoutsAreRecognized()
    {
        // Each collection Nino reads and writes through its fields is checked against the runtime's layout at
        // startup, and its public API is used when the check fails. On .NET every check must pass, or the fast
        // paths are silently off.
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.List, "List<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.Stack, "Stack<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.Collection, "Collection<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.Queue, "Queue<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.SortedList, "SortedList<TKey, TValue>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.SortedSet, "SortedSet<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.SortedDictionary, "SortedDictionary<TKey, TValue>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.HashSet, "HashSet<T>");
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.Dictionary, "Dictionary<TKey, TValue>");
    }

#if NET9_0_OR_GREATER && !NINO_CORE_NETSTANDARD
    [TestMethod]
    public void LayoutsByNameMatchTheMirrors()
    {
        // The net10.0 build finds List<T>, Stack<T>, Queue<T>, SortedList<TKey, TValue> and LinkedList<T> by their
        // fields' names (UnsafeAccessor) first; every other build by the mirror classes. Both must give the same
        // offsets, so both read and write the same bytes (the netstandard test runs take the mirrors alone).
        Assert.IsTrue(Nino.Core.Internal.CollectionViews.ByNameMatchesMirrors());
    }
#endif
}
