namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    // An array with an origin. Some filters read history at negative offsets.
    // Check address arithmetic even though the signal arithmetic deliberately wraps.
    internal readonly struct Window<T>(T[] storage, int first = 0)
    {
        private readonly T[] data = storage;
        private readonly int start = first;
        private T[] Storage => data ?? throw new InvalidDataException("Missing decoder buffer");
        internal ref T this[long index] => ref Storage[checked(start + (int)index)];
        internal ref T this[ulong index] => ref this[checked((long)index)];
        internal uint Length => checked((uint)(Storage.Length - start));
        internal Span<T> Span => Storage.AsSpan(start);
        internal bool Present => data != null;
        public static implicit operator Window<T>(T[] values) => new(values);
        public static Window<T> operator +(Window<T> x, long n) => new(x.data, checked(x.start + (int)n));
        public static Window<T> operator -(Window<T> x, long n) => x + -n;
        public static int operator -(Window<T> x, Window<T> y) => ReferenceEquals(x.data, y.data) ? x.start - y.start : throw new InvalidDataException("Mismatched decoder buffers");
        public static Window<T> operator ++(Window<T> x) => x + 1;
        public static bool operator ==(Window<T> x, Window<T> y) => x.start == y.start && x.data == y.data;
        public static bool operator !=(Window<T> x, Window<T> y) => !(x == y);
        public override bool Equals(object? obj) => obj is Window<T> window && window == this;
        public override int GetHashCode() => HashCode.Combine(data, start);
    }

    private static Window<T> Objects<T>(int count) where T : new()
    {
        T[] items = new T[count];
        for (int i = 0; i < count; i++) items[i] = new T();
        return items;
    }

    private static Window<Window<T>> Rows<T>(int count, int size)
    {
        Window<T>[] rows = new Window<T>[count];
        for (int i = 0; i < count; i++) rows[i] = new T[size];
        return rows;
    }

    private static bool IsSet(long value) => value != 0;
    private static bool IsSet(ulong value) => value != 0;
    private static bool IsSet<T>(Window<T> slice) => slice.Present;
    private static bool IsSet<T>(T value) where T : class => value != null;
    private static void Clear<T>(Window<T> dst, long n) => dst.Span[..checked((int)n)].Clear();
    private static void Copy<T>(Window<T> src, Window<T> dst, long n) => src.Span[..checked((int)n)].CopyTo(dst.Span);
    private static void InvalidBuffer() => throw new InvalidDataException("Exceeded control buffer limit");
    private static void SkipSpan(Intake input)
    {
        var first = input.span[0];
        for (int i = 1; i < input.nspans; i++) input.span[i - 1] = input.span[i];
        input.span[input.nspans - 1] = first;
    }
    private static int ClassIndex(CarrierClass cls)
    {
        for (int i = 0; i < mqa_carrier_classes.Length; i++)
            if (mqa_carrier_classes[i] == cls) return i;
        throw new InvalidDataException("Unknown carrier class");
    }
}
