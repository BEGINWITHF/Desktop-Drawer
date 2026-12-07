namespace DesktopDrawer.Helpers;

/// <summary>
/// Tracks the travel and velocity of one continuous swipe.
///
/// The velocity window is short on purpose: it should describe the last part of
/// the gesture, not the average of the whole movement. The projected end adds
/// the distance the fingers would still cover while the page decelerates, which
/// is what lets a short, fast flick settle forward instead of snapping back.
///
/// The constants mirror the feel of niri's swipe tracker (150 ms history,
/// deceleration projection), reimplemented for the Windows wheel stream.
/// </summary>
internal sealed class SwipeMotionTracker
{
    private const double HistoryMilliseconds = 150.0;

    // A projected end of position + velocity / 3 matches the exponential
    // deceleration used by touchpad scroll gestures closely enough for a page.
    private const double ProjectionSeconds = 1.0 / 3.0;

    private readonly Queue<Sample> _samples = [];
    private long _lastTimestamp;

    /// <summary>Signed travel accumulated during the current gesture.</summary>
    public double Position { get; private set; }

    /// <summary>Signed travel per second over the recent history.</summary>
    public double Velocity
    {
        get
        {
            if (_samples.Count < 2)
            {
                return 0;
            }

            Sample first = _samples.Peek();
            Sample last = _samples.Last();
            double seconds = (last.Timestamp - first.Timestamp) / 1000.0;
            if (seconds <= 0)
            {
                return 0;
            }

            double distance = _samples.Sum(sample => sample.Delta);
            return distance / seconds;
        }
    }

    /// <summary>
    /// Where the gesture would come to rest if the fingers kept decelerating.
    /// </summary>
    public double ProjectedEnd => Position + (Velocity * ProjectionSeconds);

    public void Push(double delta, long timestamp)
    {
        // Wheel timestamps can repeat within one message burst. Treat them as
        // the same instant instead of letting the queue go backwards.
        if (timestamp < _lastTimestamp)
        {
            timestamp = _lastTimestamp;
        }

        _lastTimestamp = timestamp;
        Position += delta;
        _samples.Enqueue(new Sample(delta, timestamp));

        while (_samples.Count > 1 &&
               timestamp - _samples.Peek().Timestamp > HistoryMilliseconds)
        {
            _samples.Dequeue();
        }
    }

    public void Reset()
    {
        Position = 0;
        _lastTimestamp = 0;
        _samples.Clear();
    }

    private readonly record struct Sample(double Delta, long Timestamp);
}
