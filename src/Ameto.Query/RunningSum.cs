namespace Ameto.Query;

/// <summary>
/// A sum of numbers that keeps what each addition rounds away (Neumaier), and gives it back at the end. Rows read off the columns
/// of a page do not come in the order events do, and 0.1 + 0.2 + 0.3 added plainly depends on it in the last digit. Two orders
/// may still differ there, but only where the exact sum lies next to the middle of two doubles.
/// </summary>
internal struct RunningSum
{
    private double _sum, _lost;

    public void Add(double number)
    {
        double sum = _sum + number;
        _lost += Math.Abs(_sum) >= Math.Abs(number) ? _sum - sum + number : number - sum + _sum;
        _sum   = sum;
    }

    /// <summary>Not finite where the numbers together are past what a double holds.</summary>
    public readonly double Value => double.IsFinite(_sum) ? _sum + _lost : _sum;
}
