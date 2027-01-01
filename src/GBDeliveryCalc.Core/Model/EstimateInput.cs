using System.Text.Json.Serialization;

namespace GBDeliveryCalc.Core.Model;

/// <summary>A job stop after the first one on a multi-stop trip.</summary>
public sealed record JobStop
{
    public string Address { get; init; } = "";
    public int InstallMinutes { get; init; }
}

/// <summary>Everything the calculator needs. Saved verbatim (as a snapshot) with each estimate.</summary>
public sealed record EstimateInput
{
    public TeamSnapshot? Team { get; init; }
    public VehicleSnapshot? Vehicle { get; init; }

    /// <summary>True when staff picked a vehicle other than the team's default for this estimate only.</summary>
    public bool VehicleOverridden { get; init; }

    public string OriginAddress { get; init; } = "";
    public string DestinationQuery { get; init; } = "";

    /// <summary>The full address staff confirmed (or typed).</summary>
    public string DestinationAddress { get; init; } = "";

    /// <summary>Provider that supplied <see cref="DestinationAddress"/>; null when staff typed it or it was
    /// copied into the editable job-address field (Google confirmed this is allowed, 2026-11-19).</summary>
    public string? DestinationProviderName { get; init; }

    /// <summary>False when the address provider's terms do not clearly permit storing the address.</summary>
    public bool DestinationProviderPermitsRetention { get; init; } = true;

    public TripType TripType { get; init; } = TripType.RoundTrip;
    public RouteFigures? Route { get; init; }

    /// <summary>Installation time at the first (or only) stop.</summary>
    public int InstallMinutes { get; init; } = CompanySettings.FactoryDefaultInstallMinutes;

    /// <summary>Most job stops on one trip. Google looks up a trip of this size in one basic-rate request.</summary>
    public const int MaxStops = 10;

    /// <summary>Stops after the job address, in driving order. Empty for a single-stop trip.</summary>
    public IReadOnlyList<JobStop> AdditionalStops { get; init; } = [];

    /// <summary>Company setting at the time: travel and installation hours are each rounded up to whole hours.</summary>
    public bool RoundLaborHoursUp { get; init; }

    public FuelPrice? Fuel { get; init; }

    /// <summary>Estimate-level override of paid team hours. Null = (costed) drive time + installation time.</summary>
    public decimal? PaidHoursOverride { get; init; }

    public IReadOnlyList<DirectCost> OtherDirectCosts { get; init; } = [];

    public string Notes { get; init; } = "";

    /// <summary>The first (or only) stop: the confirmed address, or what staff typed.</summary>
    [JsonIgnore] public string FirstStopAddress => string.IsNullOrWhiteSpace(DestinationAddress) ? DestinationQuery : DestinationAddress;

    [JsonIgnore] public bool IsMultiStop => AdditionalStops.Count > 0;

    /// <summary>Every job stop in driving order.</summary>
    [JsonIgnore]
    public IReadOnlyList<JobStop> Stops =>
        [new JobStop { Address = FirstStopAddress, InstallMinutes = InstallMinutes }, .. AdditionalStops];

    /// <summary>"Round trip", or "Round trip, 3 stops".</summary>
    [JsonIgnore] public string TripLabel => TripType.Label() + (IsMultiStop ? $", {Stops.Count} stops" : "");

    public RouteKey CurrentRouteKey => new(OriginAddress, FirstStopAddress, TripType, AdditionalStops.Select(s => s.Address));
}
