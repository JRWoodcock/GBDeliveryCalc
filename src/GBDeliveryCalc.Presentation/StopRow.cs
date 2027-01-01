using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using GBDeliveryCalc.Core.Integrations;
using GBDeliveryCalc.Core.Model;

namespace GBDeliveryCalc.Presentation;

/// <summary>An editable job stop after the first one: address (with its own lookup) and installation time.</summary>
public sealed partial class StopRow : ObservableObject
{
    /// <summary>Position on the trip; the job address is stop 1, so rows start at 2.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(AddressName), nameof(HoursName), nameof(MinutesName))]
    public partial int Number { get; set; }

    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string InstallHoursText { get; set; } = "0";
    [ObservableProperty] public partial string InstallMinutesText { get; set; } = "0";
    [ObservableProperty] public partial PlaceCandidate? SelectedCandidate { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial bool ShowPoweredByGoogle { get; set; }

    public ObservableCollection<PlaceCandidate> Candidates { get; } = [];

    public string Title => $"Stop {Number}";

    // Spoken by screen readers.
    public string AddressName => $"Stop {Number} address";
    public string HoursName => $"Stop {Number} installation hours";
    public string MinutesName => $"Stop {Number} installation minutes";

    public void ClearLookup()
    {
        Candidates.Clear();
        SelectedCandidate = null;
        ShowPoweredByGoogle = false;
        Message = "";
    }

    public JobStop ToModel(int installMinutes) => new() { Address = Address.Trim(), InstallMinutes = installMinutes };
}
