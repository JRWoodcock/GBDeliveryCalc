using System.Text.Json;
using System.Text.Json.Nodes;
using GBDeliveryCalc.Core.Calculation;
using GBDeliveryCalc.Core.Integrations;
using GBDeliveryCalc.Core.Model;
using GBDeliveryCalc.Core.Quotes;
using GBDeliveryCalc.Presentation;
using GBDeliveryCalc.Services;
using GBDeliveryCalc.Services.Google;

namespace GBDeliveryCalc.Tests;

public class MultiStopTests
{
    private const string Second = "City Hall, Meridian, MS";
    private const string Third = "City Hall, Laurel, MS";

    private static EstimateInput TwoStops()
    {
        var input = TestData.Neshoba() with { AdditionalStops = [new JobStop { Address = Second, InstallMinutes = 90 }] };
        return input with { Route = RouteFigures.ManualTripTotal(TripType.RoundTrip, 250m, 268, input.CurrentRouteKey) with { StopCount = 2 } };
    }

    // ---------------- calculation ----------------
    [Fact]
    public void Installation_time_is_summed_over_the_stops()
    {
        var input = TwoStops();
        var r = EstimateCalculator.Calculate(input);
        Assert.Equal(270, r.InstallMinutes);
        Assert.Equal(180.00m, r.InstallationLaborCost); // 4.5 h × $40
        Assert.Equal(454.59m, r.TotalDirectCost); // $394.59 + 1.5 h × $40
        Assert.Contains("stop 1: 3 h 00 min, stop 2: 1 h 30 min", r.CostLines[1].Detail);

        var text = CostEstimateFormatter.Format(input, r);
        Assert.Contains("Trip: Round trip, 2 stops, 250.0 mi", text);
        Assert.Contains($"  1. {TestData.Destination} (installation 3 h 00 min)", text);
        Assert.Contains($"  2. {Second} (installation 1 h 30 min)", text);
        Assert.DoesNotContain("Job site:", text);
    }

    [Fact]
    public void Round_up_applies_to_the_trips_installation_total()
    {
        var r = EstimateCalculator.Calculate(TwoStops() with { RoundLaborHoursUp = true });
        Assert.Equal(5m, r.InstallHoursCosted);
    }

    [Fact]
    public void A_stop_without_an_address_makes_the_total_incomplete()
    {
        var input = TwoStops() with { AdditionalStops = [new JobStop { InstallMinutes = 60 }] };
        Assert.Contains("Address for stop 2", EstimateCalculator.Calculate(input).CostIssues);
    }

    [Fact]
    public void Route_key_depends_on_the_stops_and_their_order()
    {
        static RouteKey Key(params string[] later) => new("a", "b", TripType.RoundTrip, later);
        Assert.Equal(Key("c", " D "), Key("C", "d"));
        Assert.NotEqual(Key("c", "d"), Key("d", "c"));
        Assert.NotEqual(Key(), Key(""));
        Assert.Equal((1, 2, 3), (Key().StopCount, Key("").StopCount, Key("c", "d").StopCount));
    }

    // ---------------- Google ----------------
    private static IRoutingProvider Google(GoogleStub stub) => ProviderFactory.Create("AIzaTEST-not-a-real-key", new HttpClient(stub)).Routing;
    private static GoogleStub Legs(string legs) => new((_, _) => GoogleStub.Json($$"""{"routes":[{"legs":[{{legs}}]}]}"""));

    [Fact]
    public async Task Google_round_trip_is_one_request_through_every_stop_and_back()
    {
        var stub = Legs("""{"distanceMeters":16093,"duration":"600s"},{"distanceMeters":32187,"duration":"1200s"},{"distanceMeters":48280,"duration":"1800s"}""");
        var r = await Google(stub).GetMultiStopRouteAsync("Shop", ["A", "B"], TripType.RoundTrip);

        var seen = Assert.Single(stub.Requests);
        Assert.Equal(GoogleRouting.MultiStopFieldMask, seen.Headers["X-Goog-FieldMask"]);
        Assert.Equal("Shop", seen.Json.GetProperty("origin").GetProperty("address").GetString());
        Assert.Equal("Shop", seen.Json.GetProperty("destination").GetProperty("address").GetString());
        Assert.Equal(["A", "B"], seen.Json.GetProperty("intermediates").EnumerateArray().Select(x => x.GetProperty("address").GetString()!));
        Assert.Equal([new RouteLeg(10m, 10), new RouteLeg(20m, 20)], r.StopLegs);
        Assert.Equal(new RouteLeg(30m, 30), r.Return);
    }

    [Fact]
    public async Task Google_one_way_ends_at_the_last_stop_and_accepts_a_zero_length_leg()
    {
        var stub = Legs("""{"distanceMeters":16093,"duration":"600s"},{"duration":"0s"}""");
        var r = await Google(stub).GetMultiStopRouteAsync("Shop", ["A", "A"], TripType.OneWay);
        var json = stub.Requests.Single().Json;
        Assert.Equal("A", json.GetProperty("destination").GetProperty("address").GetString());
        Assert.Equal(1, json.GetProperty("intermediates").GetArrayLength());
        Assert.Equal(new RouteLeg(0m, 0), r.StopLegs[1]);
        Assert.Null(r.Return);
    }

    [Theory]
    [InlineData("""{}""", "no driving route")]
    [InlineData("""{"routes":[{"legs":[{"distanceMeters":1,"duration":"1s"}]}]}""", "did not cover every stop")]
    [InlineData("""{"routes":[{"legs":[{"duration":"1s"},{"distanceMeters":5},{"duration":"1s"}]}]}""", "no duration")]
    public async Task Google_answers_that_miss_a_stop_are_refused(string json, string expected)
    {
        var routing = Google(new GoogleStub((_, _) => GoogleStub.Json(json)));
        var ex = await Assert.ThrowsAsync<ProviderUnavailableException>(() => routing.GetMultiStopRouteAsync("Shop", ["A", "B"], TripType.RoundTrip));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task Too_many_or_blank_stops_are_refused_without_a_request()
    {
        var stub = Legs("");
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => Google(stub).GetMultiStopRouteAsync("Shop", Enumerable.Repeat("A", 11).ToList(), TripType.OneWay));
        await Assert.ThrowsAsync<ProviderUnavailableException>(() => Google(stub).GetMultiStopRouteAsync("Shop", ["A", " "], TripType.OneWay));
        Assert.Empty(stub.Requests);
    }

    // ---------------- screen workflow ----------------
    private static async Task<(MainViewModel Vm, FakeRouting Routing, TempDatabase Db, EstimatorServices Services)> StartAsync(FakeRouting? fake = null)
    {
        var routing = fake ?? FakeRouting.BothLegs();
        var (vm, _, db, services) = await WorkflowTests.CreateAsync(_ => new IntegrationSet(new FakePlaces(), routing, new NotConfiguredFuelPriceSource("n/a")));
        await WorkflowTests.SetUpTeamsAsync(vm.Settings);
        return (vm, routing, db, services);
    }

    private static StopRow Add(NewEstimateViewModel e, string address)
    {
        e.AddStopCommand.Execute(null);
        e.ExtraStops[^1].Address = address;
        return e.ExtraStops[^1];
    }

    [Fact]
    public async Task Lookup_fills_trip_totals_and_shows_each_leg()
    {
        var (vm, routing, db, _) = await StartAsync();
        using var _db = db;
        var e = vm.NewEstimate;
        await WorkflowTests.EnterNeshobaAddressAsync(e);
        Assert.False(e.IsMultiStop);

        e.AddStopCommand.Execute(null);
        var stop = e.ExtraStops.Single();
        Assert.Equal(("3", "0", 2), (stop.InstallHoursText, stop.InstallMinutesText, stop.Number)); // company default
        Assert.True(e.ManualIsTripTotal);
        Assert.Equal("251", e.ManualMilesText); // the single-stop round trip, now as a total...
        Assert.True(e.RouteIsStale); // ...that doesn't cover the new stop
        Assert.Contains("Address for stop 2", e.CostIssues);
        Assert.Equal("Incomplete", e.TotalCostText);

        stop.Address = "Neshoba";
        await e.SearchStopCommand.ExecuteAsync(stop);
        stop.SelectedCandidate = stop.Candidates.Single();
        await e.ConfirmStopCommand.ExecuteAsync(stop);

        Assert.Empty(stop.Candidates);
        var call = Assert.Single(routing.MultiStopRequests);
        Assert.Equal(["Neshoba Central High School", "1125 Golf Course Rd, Philadelphia, MS 39350, USA"], call.Stops);
        Assert.Equal("80.2", e.ManualMilesText); // 10.1 + 20.1 + 50
        Assert.Equal(("1", "27"), (e.ManualDriveHoursText, e.ManualDriveMinutesText)); // 11 + 21 + 55
        Assert.False(e.RouteIsStale);
        Assert.Contains("Round trip, 2 stops: 80.2 mi total", e.TripSummary);
        Assert.Equal(["Start → stop 1: 10.1 mi, 0 h 11 min", "Stop 1 → stop 2: 20.1 mi, 0 h 21 min", "Stop 2 → start: 50.0 mi, 0 h 55 min"],
            e.RouteLegsText.Split(Environment.NewLine));
        Assert.NotEqual("Incomplete", e.TotalCostText);
        Assert.DoesNotContain(e.CostNotes, n => n.Contains("doubling"));
    }

    [Fact]
    public async Task One_way_drops_the_way_back_and_round_trip_restores_it()
    {
        var (vm, routing, db, _) = await StartAsync();
        using var _db = db;
        var e = vm.NewEstimate;
        await WorkflowTests.EnterNeshobaAddressAsync(e);
        Add(e, Second);
        await e.RunRouteLookupCommand.ExecuteAsync(null);

        e.IsRoundTrip = false;
        Assert.Equal("30.2", e.ManualMilesText);
        Assert.False(e.RouteIsStale);
        e.IsRoundTrip = true;
        Assert.Equal("80.2", e.ManualMilesText);
        Assert.Single(routing.MultiStopRequests);
    }

    [Fact]
    public async Task Reordering_or_removing_stops_makes_the_figures_stale()
    {
        var (vm, routing, db, _) = await StartAsync();
        using var _db = db;
        var e = vm.NewEstimate;
        await WorkflowTests.EnterNeshobaAddressAsync(e);
        e.InstallHoursText = "4";
        var second = Add(e, Second);
        second.InstallHoursText = "1";
        var third = Add(e, Third);
        await e.RunRouteLookupCommand.ExecuteAsync(null);
        Assert.False(e.RouteIsStale);

        e.MoveStopUpCommand.Execute(third);
        Assert.Equal([Third, Second], e.ExtraStops.Select(s => s.Address));
        Assert.Equal([2, 3], e.ExtraStops.Select(s => s.Number));
        Assert.True(e.RouteIsStale);
        Assert.Equal("", e.RouteLegsText);
        e.MoveStopDownCommand.Execute(third);
        Assert.False(e.RouteIsStale); // back to the order that was looked up

        e.MoveStopUpCommand.Execute(second); // swaps with stop 1, installation time included
        Assert.Equal(Second, e.DestinationAddress);
        Assert.Equal("1", e.InstallHoursText);
        Assert.Equal(("Neshoba Central High School", "4"), (e.ExtraStops[0].Address, e.ExtraStops[0].InstallHoursText));
        Assert.True(e.RouteIsStale);
        await e.RunRouteLookupCommand.ExecuteAsync(null);
        Assert.Equal([Second, "Neshoba Central High School", Third], routing.MultiStopRequests[^1].Stops);

        e.RemoveStopCommand.Execute(e.ExtraStops[1]);
        e.RemoveStopCommand.Execute(e.ExtraStops[0]);
        Assert.False(e.IsMultiStop);
        Assert.True(e.RouteIsStale);
        await e.RunRouteLookupCommand.ExecuteAsync(null);
        Assert.False(e.RouteIsStale);
        Assert.Equal("251", e.ManualMilesText);
    }

    [Fact]
    public async Task Manual_figures_work_without_a_lookup()
    {
        var (vm, _, db, _) = await WorkflowTests.CreateAsync();
        using var _db = db;
        await WorkflowTests.SetUpTeamsAsync(vm.Settings);
        var e = vm.NewEstimate;
        WorkflowTests.EnterNeshoba(e);
        var stop = Add(e, Second);
        stop.InstallHoursText = "1";
        stop.InstallMinutesText = "30";

        Assert.Equal("250", e.ManualMilesText); // per leg became the same trip as a total
        Assert.Equal(("4", "28"), (e.ManualDriveHoursText, e.ManualDriveMinutesText));
        Assert.True(e.RouteIsStale);
        e.ConfirmRouteFiguresCommand.Execute(null);
        Assert.Equal("$454.59", e.TotalCostText);

        e.IsRoundTrip = false; // the way back is unknown, so the total isn't halved
        Assert.Equal("250", e.ManualMilesText);
        Assert.True(e.RouteIsStale);
        e.ManualMilesText = "140";
        Assert.False(e.RouteIsStale);

        stop.InstallMinutesText = "x";
        Assert.Contains(e.CostIssues, i => i.StartsWith("Stop 2 installation", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_lookup_reports_it_and_keeps_the_figures()
    {
        var (vm, _, db, _) = await StartAsync(new FakeRouting());
        using var _db = db;
        var e = vm.NewEstimate;
        WorkflowTests.EnterNeshoba(e);
        Add(e, Second);
        await e.RunRouteLookupCommand.ExecuteAsync(null);
        Assert.Contains("could not reach Google", e.LookupMessage);
        Assert.Equal("250", e.ManualMilesText);
        Assert.True(e.RouteIsStale);
    }

    [Fact]
    public async Task At_most_ten_stops()
    {
        var (vm, _, db, _) = await StartAsync();
        using var _db = db;
        var e = vm.NewEstimate;
        for (var i = 0; i < 15; i++) e.AddStopCommand.Execute(null);
        Assert.Equal(10, e.StopCount);
        Assert.False(e.CanAddStop);
    }

    [Fact]
    public async Task Save_history_search_and_edit_keep_the_stops()
    {
        var (vm, routing, db, services) = await StartAsync();
        using var _db = db;
        var e = vm.NewEstimate;
        await WorkflowTests.EnterNeshobaAddressAsync(e);
        Add(e, Second).InstallHoursText = "1";
        await e.RunRouteLookupCommand.ExecuteAsync(null);
        var total = e.TotalCostText;
        await e.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Saved estimate", e.StatusMessage);
        await e.StartNewAsync();
        Assert.False(e.IsMultiStop);

        var h = vm.History;
        h.SearchText = "meridian"; // found by a later stop
        await h.LoadAsync();
        var id = Assert.Single(h.Estimates).Id;
        await h.SelectAsync(id);
        Assert.Contains($"→ Neshoba Central High School → {Second}; Round trip, 2 stops", h.RouteText);
        Assert.Contains("Stop 2 → start: 50.0 mi", h.RouteText);

        var saved = (await services.Estimates.GetAsync(id))!;
        await e.LoadForEditAsync(saved);
        Assert.Equal(Second, e.ExtraStops.Single().Address);
        Assert.Equal("1", e.ExtraStops.Single().InstallHoursText);
        Assert.Equal(total, e.TotalCostText);
        Assert.False(e.RouteIsStale);
        e.IsRoundTrip = false; // the saved legs still work
        Assert.Equal("30.2", e.ManualMilesText);
        Assert.Single(routing.MultiStopRequests);
    }

    [Fact]
    public void Estimates_saved_before_multi_stop_trips_stay_current()
    {
        var input = TestData.Neshoba();
        var json = JsonNode.Parse(JsonSerializer.Serialize(input))!;
        json.AsObject().Remove("AdditionalStops");
        json["Route"]!.AsObject().Remove("StopCount");
        json["Route"]!.AsObject().Remove("StopLegs");
        json["Route"]!["Key"]!.AsObject().Remove("LaterStops");
        json["CurrentRouteKey"]!.AsObject().Remove("LaterStops");
        Assert.DoesNotContain("Stop", json.ToJsonString());
        var old = json.Deserialize<EstimateInput>()!;
        Assert.False(old.IsMultiStop);
        Assert.Equal(394.59m, EstimateCalculator.Calculate(old).TotalDirectCost);
    }
}
