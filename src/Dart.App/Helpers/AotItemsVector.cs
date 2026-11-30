using System.Collections;

namespace Dart.App.Helpers;

/// <summary>
/// NativeAOT-safe WinRT vector adapter for WinUI 3 <c>ItemsRepeater.ItemsSource</c> and
/// <c>AutoSuggestBox.ItemsSource</c>.
/// Declared <c>partial</c> implementing <see cref="IList{T}"/> (<see cref="object"/>),
/// <see cref="IReadOnlyList{T}"/> (<see cref="object"/>), and <see cref="IList"/> so CsWinRT's
/// AOT source generator emits compile-time <c>IVector&lt;object&gt;</c> and <c>IBindableVector</c>
/// CCW vtables without relying on runtime reflection or unsupported CLR array marshalling.
/// </summary>
internal sealed partial class AotItemsVector : IList<object>, IReadOnlyList<object>, IList
{
    private readonly int _count;
    private readonly IReadOnlyList<string>? _strings;

    private AotItemsVector(int count, IReadOnlyList<string>? strings)
    {
        _count = count;
        _strings = strings;
    }

    public static object? FromCount(int count) => count > 0 ? new AotItemsVector(count, null) : null;

    public static object? FromStrings(IReadOnlyList<string>? items) =>
        items is { Count: > 0 } ? new AotItemsVector(items.Count, items) : null;

    public int Count => _count;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public object this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count)
                throw new ArgumentOutOfRangeException(nameof(index));
            return _strings != null ? _strings[index] : index;
        }
        set => throw new NotSupportedException();
    }

    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException();
    }

    public int IndexOf(object? item)
    {
        if (_strings != null)
        {
            if (item is not string target) return -1;
            for (var i = 0; i < _strings.Count; i++)
            {
                if (string.Equals(_strings[i], target, StringComparison.Ordinal))
                    return i;
            }
            return -1;
        }
        return item is int idx && (uint)idx < (uint)_count ? idx : -1;
    }

    public bool Contains(object? item) => IndexOf(item) >= 0;

    public void CopyTo(object[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (var i = 0; i < _count; i++)
            array[arrayIndex + i] = this[i];
    }

    public void CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (var i = 0; i < _count; i++)
            array.SetValue(this[i], index + i);
    }

    public IEnumerator<object> GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Add(object item) => throw new NotSupportedException();
    int IList.Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object item) => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    public bool Remove(object item) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
