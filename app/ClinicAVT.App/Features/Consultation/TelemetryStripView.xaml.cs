using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ClinicAVT.App.Core.Features.Consultation;
using System;

namespace ClinicAVT.App.Features.Consultation;

public sealed partial class TelemetryStripView : UserControl
{
    public TelemetryViewModel ViewModel { get; }

    public TelemetryStripView(TelemetryViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        UpdateEcgLine();
    }

    private void OnViewModelPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TelemetryViewModel.EcgPointsData))
            return;

        if (DispatcherQueue.HasThreadAccess)
        {
            UpdateEcgLine();
        }
        else
        {
            DispatcherQueue.TryEnqueue(UpdateEcgLine);
        }
    }

    private void UpdateEcgLine()
    {
        var points = new PointCollection();

        foreach (string pair in ViewModel.EcgPointsData.Split(
            ' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var xy = pair.Split(',');
            if (xy.Length != 2) continue;

            if (double.TryParse(
                    xy[0],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double x)
                && double.TryParse(
                    xy[1],
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double y))
            {
                points.Add(new Windows.Foundation.Point(x, y));
            }
        }

        EcgLine.Points = points;
    }

    private async void OnMeasureBpClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.TriggerBpAsync();
    }
}