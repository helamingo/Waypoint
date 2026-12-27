namespace Waypoint;

/// <summary>A named series of (seconds since the launcher started, value) points with the colour its chart draws it in.
/// The ring buffer itself is the shared <see cref="TimingSeries"/>.</summary>
sealed class TimeSeries(string name, System.Windows.Media.Color color, int capacity = 3600) : TimingSeries(name, capacity)
{
    public System.Windows.Media.Color Color { get; set; } = color;
}
