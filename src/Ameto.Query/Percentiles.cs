namespace Ameto.Query;

/// <summary>
/// The numbers of one column of one group, as far as a percentile needs them.
///
/// <para>The first <see cref="ExactValues"/> are kept as they are, and a percentile of those is one of them. Past that it is
/// counted how many fall into each bucket, and a bucket is <see cref="Width"/> of its values wide — so that whatever the numbers
/// are, from microseconds to hours, the one shown is within that of the one that stands at the percentile, in a few kilobytes
/// for any count of them.</para>
///
/// <para>The greatest value of each bucket is remembered, and it is the one shown: a percentile is always a number that was there,
/// with its own digits, and not the middle of a bucket; and it is the same one in whatever order the numbers came.</para>
/// </summary>
internal sealed class Percentiles
{
    /// <summary>The most a percentile shown differs from the exact one, as a part of it.</summary>
    public const double Width = 0.01;

    /// <summary>Numbers kept one by one.</summary>
    public const int ExactValues = 64;

    private static readonly double LogStep = Math.Log(1 + Width);

    private double[]? _exact = new double[4];
    private int      _count;
    private int      _zeros;
    private double   _least    = double.PositiveInfinity;
    private double   _greatest = double.NegativeInfinity;
    private Buckets  _above;       // of the positive numbers, by magnitude
    private Buckets  _below;       // of the negative ones, by magnitude too: the greatest of a bucket is the least of it by that

    /// <summary>Takes a finite number.</summary>
    /// <returns>By how many bytes this has grown, or shrunk.</returns>
    public long Add(double number)
    {
        if (number == 0) number = 0;   // one nought of the two there are
        _least    = Math.Min(_least, number);
        _greatest = Math.Max(_greatest, number);

        if (_exact is null)
        {
            _count++;
            return Put(number);
        }
        if (_count < ExactValues)
        {
            long before = _exact.Length;
            if (_count == _exact.Length) Array.Resize(ref _exact, _count * 2);
            _exact[_count++] = number;
            return (_exact.Length - before) * sizeof(double);
        }

        long grown = -_exact.Length * (long)sizeof(double);
        foreach (double kept in _exact) grown += Put(kept);
        _exact = null;
        _count++;
        return grown + Put(number);
    }

    private long Put(double number)
    {
        if (number == 0) { _zeros++; return 0; }
        return number > 0 ? _above.Add(number, keepLeast: false) : _below.Add(-number, keepLeast: true);
    }

    /// <summary>
    /// The least number that <paramref name="part"/> of all of them do not exceed; null when there are none.
    /// </summary>
    public double? At(double part)
    {
        if (_count == 0) return null;
        // 0.95 of 20 is 19 and a hair more in a double, and the hair is not another number.
        long place = Math.Clamp((long)Math.Ceiling(part * _count - 1e-9), 1, _count);

        if (_exact is not null)
        {
            Array.Sort(_exact, 0, _count);
            return _exact[place - 1];
        }

        if (place == 1)                          return _least;
        if (place == _count)                     return _greatest;
        if (place <= _below.Total)               return -_below.At(_below.Total - place + 1);
        if (place <= _below.Total + _zeros)      return 0;
        return _above.At(place - _below.Total - _zeros);
    }

    /// <summary>Counts of positive numbers, each bucket <see cref="Width"/> wider than the one before it.</summary>
    private struct Buckets
    {
        private int       _first;     // the number of the bucket at 0
        private int[]?    _counts;
        private double[]? _seen;      // the number of each bucket that is shown for it

        public long Total { get; private set; }

        /// <param name="keepLeast">Which number of the bucket stands for it: the least or the greatest. The same in every call.</param>
        public long Add(double number, bool keepLeast)
        {
            int  bucket = (int)Math.Ceiling(Math.Log(number) / LogStep);
            long grown  = MakeRoom(bucket);
            int  at     = bucket - _first;
            if (_counts![at]++ == 0 || (keepLeast ? number < _seen![at] : number > _seen![at])) _seen![at] = number;
            Total++;
            return grown;
        }

        /// <summary>The number at a place counted from the least, 1 for the first.</summary>
        public readonly double At(long place)
        {
            for (int i = 0; ; i++)
            {
                place -= _counts![i];
                if (place <= 0) return _seen![i];
            }
        }

        private long MakeRoom(int bucket)
        {
            if (_counts is null)
            {
                _first  = bucket - 8;
                _counts = new int[16];
                _seen   = new double[16];
                return 16 * (sizeof(int) + sizeof(double));
            }
            int end = _first + _counts.Length;
            if (bucket >= _first && bucket < end) return 0;

            // Half as much again on the side that was short.
            int more  = _counts.Length / 2;
            int first = bucket < _first ? bucket - more : _first;
            int last  = bucket >= end   ? bucket + more + 1 : end;
            var counts = new int[last - first];
            var seen   = new double[last - first];
            _counts.CopyTo(counts, _first - first);
            _seen!.CopyTo(seen, _first - first);
            long grown = (counts.Length - _counts.Length) * (long)(sizeof(int) + sizeof(double));
            (_first, _counts, _seen) = (first, counts, seen);
            return grown;
        }
    }
}
