using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Monitoring;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>A check's tick box under Notify during maintenance anyway (#296): saved as it's ticked.</summary>
public sealed class NotifyAnywayItem(HealthIndicator indicator, Action changed) : ObservableObject
{
    private bool _chosen;

    public HealthIndicator Indicator { get; } = indicator;
    public string          Name      { get; } = HealthThresholds.Info(indicator).Name;

    public bool Chosen
    {
        get => _chosen;
        set
        {
            if (SetProperty(ref _chosen, value))
                changed();
        }
    }

    /// <summary>As it's saved: not a change to save.</summary>
    internal void Show(bool chosen) => SetProperty(ref _chosen, chosen, nameof(Chosen));
}
