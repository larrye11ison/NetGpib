namespace NetGpib.Web.Components.Graph;

// Marks a reading as a glitch when it is far outside the recent readings of its series - for a
// single wild reading (e.g. 15 V from a 10 V standard), not for trimming noise.
//
// Why not "outside 2 standard deviations": with ordinary noise about 1 reading in 20 is beyond
// 2σ, so a long run would lose thousands of good readings and look quieter than it is; and the
// glitch itself inflates the standard deviation it's judged by. Instead the yardstick is the
// median of the last 15 accepted readings and their median absolute deviation (MAD), which one
// wild reading can't move. A reading is a glitch when it's further from that median than all of:
//   - 10× the recent scatter (10 robust standard deviations: 1.4826 × MAD each),
//   - 10× the smallest step between recent readings (the resolution, for quantised readings
//     whose MAD can be 0),
//   - 0.01 % of the median (so a meter reading the same digits over and over doesn't turn its
//     first change of one count into a glitch).
//
// A real change in the input (a step) also starts out far from the median: when 3 glitches in
// a row agree with each other, they're taken as the new level - accepted, and the window starts
// again from them.
internal sealed class GlitchDetector
{
    private const int Window = 15;
    private const int Warmup = 5;
    private const int StepConfirm = 3;
    private const double Multiple = 10;
    private const double MadToSigma = 1.4826;
    private const double RelativeFloor = 1e-4;

    private readonly Queue<double> _accepted = new();
    private readonly List<(double Time, double Value)> _run = new();
    private readonly double[] _sorted = new double[Window];
    private readonly double[] _deviations = new double[Window];

    // A good reading from before a restart.
    public void Seed(double value)
    {
        Accept(value);
        _run.Clear();
    }

    // (glitch, times of earlier readings in this run that are no longer glitches)
    public (bool Glitch, IReadOnlyList<double> Confirmed) Check(double time, double value)
    {
        if (_accepted.Count < Warmup)
        {
            Accept(value);
            _run.Clear();
            return (false, []);
        }

        var (median, limit) = Limit();
        if (Math.Abs(value - median) <= limit)
        {
            Accept(value);
            _run.Clear();
            return (false, []);
        }

        _run.Add((time, value));
        if (_run.Count > StepConfirm)
            _run.RemoveAt(0);
        if (_run.Count < StepConfirm || _run.Max(r => r.Value) - _run.Min(r => r.Value) > limit)
            return (true, []);

        // The input really changed: start again from the new level.
        _accepted.Clear();
        foreach (var r in _run)
            Accept(r.Value);
        var confirmed = _run.Take(_run.Count - 1).Select(r => r.Time).ToList();
        _run.Clear();
        return (false, confirmed);
    }

    private void Accept(double value)
    {
        _accepted.Enqueue(value);
        if (_accepted.Count > Window)
            _accepted.Dequeue();
    }

    private (double Median, double Limit) Limit()
    {
        var n = _accepted.Count;
        _accepted.CopyTo(_sorted, 0);
        Array.Sort(_sorted, 0, n);
        var median = Median(_sorted, n);

        var resolution = double.PositiveInfinity;
        for (var i = 1; i < n; i++)
        {
            var step = _sorted[i] - _sorted[i - 1];
            if (step > 0 && step < resolution)
                resolution = step;
        }
        if (double.IsPositiveInfinity(resolution))
            resolution = 0;

        for (var i = 0; i < n; i++)
            _deviations[i] = Math.Abs(_sorted[i] - median);
        Array.Sort(_deviations, 0, n);
        var mad = Median(_deviations, n);

        var limit = Math.Max(Math.Max(Multiple * MadToSigma * mad, Multiple * resolution), RelativeFloor * Math.Abs(median));
        return (median, Math.Max(limit, 1e-15));
    }

    private static double Median(double[] sorted, int n) =>
        n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
}
