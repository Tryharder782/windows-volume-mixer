using System.Windows.Controls;

namespace VolumeMixer.Controls;

public partial class VuMeterControl : System.Windows.Controls.UserControl
{
    private double _smoothedL;
    private double _smoothedR;

    public VuMeterControl()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyWidths();
    }

    public void UpdateLevels(float peakLeft, float peakRight)
    {
        double targetL = LinearToNormalizedDb(peakLeft);
        double targetR = LinearToNormalizedDb(peakRight);

        _smoothedL = targetL >= _smoothedL
            ? _smoothedL + (targetL - _smoothedL) * 0.65
            : _smoothedL * 0.80;

        _smoothedR = targetR >= _smoothedR
            ? _smoothedR + (targetR - _smoothedR) * 0.65
            : _smoothedR * 0.80;

        ApplyWidths();
    }

    public void Reset()
    {
        _smoothedL = 0;
        _smoothedR = 0;
        ApplyWidths();
    }

    private void ApplyWidths()
    {
        double maxW = ActualWidth;
        if (maxW <= 0) return;

        ChannelLFill.Width = Math.Clamp(_smoothedL, 0.0, 1.0) * maxW;
        ChannelRFill.Width = Math.Clamp(_smoothedR, 0.0, 1.0) * maxW;
    }

    private static double LinearToNormalizedDb(float amplitude)
    {
        if (amplitude <= 1e-4f) return 0.0;
        double db = 20.0 * Math.Log10(amplitude);
        return Math.Clamp((db + 54.0) / 54.0, 0.0, 1.0);
    }
}
