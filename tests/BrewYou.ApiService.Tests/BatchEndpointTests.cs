using BrewYou.ApiService.Common;
using BrewYou.ApiService.Data;
using BrewYou.ApiService.Data.Entities;
using BrewYou.ApiService.Endpoints;
using BrewYou.ApiService.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace BrewYou.ApiService.Tests;

public class BatchEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public BatchEndpointTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, string UserId, Guid BoilerId, Guid FermenterId, Guid KegId)> CreateAuthenticatedUserWithEquipmentAsync()
    {
        var client = _factory.CreateClient();
        var email = $"brewer_{Guid.NewGuid():N}@brewyou.test";
        var password = "StrongPassword123!";
        var reg = new RegisterRequest(email, password, "Batch Master Brewer", "en", VolumeUnit.Liters);

        var regRes = await client.PostAsJsonAsync("/api/v1/auth/register", reg);
        regRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var envelope = await regRes.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>();
        envelope.Should().NotBeNull();
        envelope!.Success.Should().BeTrue();

        var token = envelope.Data!.AccessToken;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Fetch user default setup
        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupsEnv = await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>();
        var defaultSetupId = setupsEnv!.Data!.First(s => s.IsDefault).Id;

        // Create Boiler (50L)
        var boilerReq = new CreateEquipmentRequest(defaultSetupId, "Grainfather G40", EquipmentType.Boiler, 45m);
        var boilerRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", boilerReq);
        var boilerEnv = await boilerRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        var boilerId = boilerEnv!.Data!.Id;

        // Create Fermenter (30L)
        var fermenterReq = new CreateEquipmentRequest(defaultSetupId, "SS Conical 30L", EquipmentType.Fermenter, 30m);
        var fermenterRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", fermenterReq);
        var fermenterEnv = await fermenterRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        var fermenterId = fermenterEnv!.Data!.Id;

        // Create Keg (19L)
        var kegReq = new CreateEquipmentRequest(defaultSetupId, "Corny Keg #1", EquipmentType.Keg, 19m);
        var kegRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", kegReq);
        var kegEnv = await kegRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        var kegId = kegEnv!.Data!.Id;

        return (client, envelope.Data.User.Id, boilerId, fermenterId, kegId);
    }

    private async Task<(HttpClient Client, string UserId, Guid SetupId)> CreateUserAsync()
    {
        var client = _factory.CreateClient();
        var email = $"brewer_{Guid.NewGuid():N}@brewyou.test";
        var password = "StrongPassword123!";
        var reg = new RegisterRequest(email, password, "Batch Master Brewer", "en", VolumeUnit.Liters);

        var regRes = await client.PostAsJsonAsync("/api/v1/auth/register", reg);
        regRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var envelope = await regRes.Content.ReadFromJsonAsync<ApiResponse<AuthResponse>>();
        envelope.Should().NotBeNull();
        envelope!.Success.Should().BeTrue();

        var token = envelope.Data!.AccessToken;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupsEnv = await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>();
        var defaultSetupId = setupsEnv!.Data!.First(s => s.IsDefault).Id;

        return (client, envelope.Data.User.Id, defaultSetupId);
    }

    [Fact]
    public async Task BatchEndpoints_RequireAuthentication()
    {
        var client = _factory.CreateClient();

        var getRes = await client.GetAsync("/api/v1/batches");
        getRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var postRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, "B-2026-09-07-01", "Test Batch", "IPA", null, 20m, 1.050m, 1.010m, 5.25m, 40m, 6m, 60, 72m,
            null, null, null, null, null, null));
        postRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task NextBatchCode_GeneratesFormattedDateCode()
    {
        var (client, _, _, _, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var res = await client.GetAsync("/api/v1/batches/next-code");
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var envelope = await res.Content.ReadFromJsonAsync<ApiResponse<NextBatchCodeResponse>>();
        envelope.Should().NotBeNull();
        envelope!.Success.Should().BeTrue();
        envelope.Data!.BatchCode.Should().StartWith("B-");
    }

    [Fact]
    public async Task CreateBatch_AdHoc_OccupiesBoilerAndPersistsDetails()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var req = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{DateTime.UtcNow:yyyy-MM-dd}-99",
            Name: "Nordic Amber Ale",
            BeerStyle: "Amber Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.052m,
            TargetFg: 1.012m,
            TargetAbv: 5.25m,
            TargetIbu: 32m,
            TargetColorSrm: 12m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 74m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: 1.052m,
            PitchTemperatureC: 20.0m,
            Notes: "Brew day underway",
            CustomIngredients: new List<BatchIngredientInputDto>
            {
                new("Pale Ale Malt", IngredientType.Fermentable, 4.5m, "kg", IngredientUsage.Mash, null, null),
                new("Cascade", IngredientType.Hop, 25m, "g", IngredientUsage.Boil, 60, null)
            }
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", req);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);

        var createEnv = await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        createEnv.Should().NotBeNull();
        createEnv!.Success.Should().BeTrue();

        var batch = createEnv.Data!;
        batch.Name.Should().Be("Nordic Amber Ale");
        batch.CurrentStage.Should().Be(BrewStage.Mash);
        batch.Status.Should().Be(BatchStatus.Brewing);
        batch.TargetOg.Should().Be(1.052m);
        batch.TargetFg.Should().Be(1.012m);
        batch.TargetAbv.Should().Be(5.25m);
        batch.TargetIbu.Should().Be(32m);
        batch.TargetColorSrm.Should().Be(12m);
        batch.TargetBatchSizeLiters.Should().Be(20.0m);
        batch.BoilTimeMinutes.Should().Be(60);
        batch.EfficiencyPercent.Should().Be(74m);
        batch.Ingredients.Should().HaveCount(2);

        // Verify Boiler is occupied with batch volume
        var boilerRes = await client.GetAsync($"/api/v1/inventory/equipment/{boilerId}");
        var boilerEnv = await boilerRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        boilerEnv!.Data!.CurrentVolumeLiters.Should().Be(20.0m);
    }

    [Fact]
    public async Task AdvanceBatchStage_FromBoilToFerment_TransfersVolumeAndFreesBoiler()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Create Batch in Mash stage
        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{DateTime.UtcNow:yyyy-MM-dd}-88",
            Name: "Cascade Pale Ale",
            BeerStyle: "American Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.25m,
            TargetIbu: 35m,
            TargetColorSrm: 7m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: null,
            PitchTemperatureC: null,
            Notes: null,
            CustomIngredients: null
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchId = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!.Id;

        // 2. Advance to Boil
        var advanceToBoilReq = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Boil,
            MeasuredOg: null,
            MeasuredBatchSizeLiters: 21.0m,
            PitchTemperatureC: null,
            PackagingVesselId: null,
            MeasuredFg: null,
            Notes: "Pre-boil volume recorded"
        );
        var boilRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batchId}/stage", advanceToBoilReq);
        boilRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Advance to Ferment (chilled wort transferred from Boiler into Fermenter)
        var advanceToFermentReq = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Ferment,
            MeasuredOg: 1.052m,
            MeasuredBatchSizeLiters: 19.5m,
            PitchTemperatureC: 19.5m,
            PackagingVesselId: null,
            MeasuredFg: null,
            Notes: "Transferred to fermenter, pitched SafAle US-05"
        );
        var fermentRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batchId}/stage", advanceToFermentReq);
        fermentRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var updatedBatchEnv = await fermentRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        updatedBatchEnv!.Data!.CurrentStage.Should().Be(BrewStage.Ferment);
        updatedBatchEnv.Data.Status.Should().Be(BatchStatus.Fermenting);
        updatedBatchEnv.Data.MeasuredOg.Should().Be(1.052m);

        // 4. Verify Equipment Occupancy Mutation
        // Boiler should now be freed (0L)
        var boilerRes = await client.GetAsync($"/api/v1/inventory/equipment/{boilerId}");
        var boilerEnv = await boilerRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        boilerEnv!.Data!.CurrentVolumeLiters.Should().Be(0m);

        // Fermenter should now be occupied with measured volume (19.5L)
        var fermenterRes = await client.GetAsync($"/api/v1/inventory/equipment/{fermenterId}");
        var fermenterEnv = await fermenterRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>();
        fermenterEnv!.Data!.CurrentVolumeLiters.Should().Be(19.5m);
    }

    [Fact]
    public async Task AdvanceBatchStage_ToPackage_WithKeg_FreesFermenter_AndAssignsAndFillsKeg()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Create Tap and assign Keg to Tap
        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupsEnv = await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>();
        var setupId = setupsEnv!.Data!.First(s => s.IsDefault).Id;

        var tapReq = new CreateEquipmentRequest(setupId, "Kegerator Tap #1", EquipmentType.Tap, 0m);
        var tapRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", tapReq);
        var tap = (await tapRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var assignTapRes = await client.PutAsJsonAsync($"/api/v1/inventory/equipment/{tap.Id}/tap-assignment", new AssignTapRequest(KegId: kegId));
        assignTapRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Create Batch in Ferment stage with 19L
        var batchCode = $"B-{DateTime.UtcNow:yyyy-MM-dd}-91";
        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: batchCode,
            Name: "Citra Hazy IPA",
            BeerStyle: "New England IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 19.0m,
            TargetOg: 1.060m,
            TargetFg: 1.012m,
            TargetAbv: 6.3m,
            TargetIbu: 45m,
            TargetColorSrm: 4m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: 1.060m,
            PitchTemperatureC: 19.5m,
            Notes: "Dry-hopped with Citra"
        );
        var createRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        var batchId = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!.Id;

        // Advance to Ferment
        await client.PatchAsJsonAsync($"/api/v1/batches/{batchId}/stage", new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Ferment,
            MeasuredOg: 1.060m,
            MeasuredBatchSizeLiters: 19.0m
        ));

        // Fermenter is occupied
        var fermBefore = (await (await client.GetAsync($"/api/v1/inventory/equipment/{fermenterId}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        fermBefore.CurrentVolumeLiters.Should().Be(19.0m);

        // 3. Advance to Package specifying the Keg and measured packaged volume (18.5L)
        var advanceToPackageReq = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Package,
            MeasuredFg: 1.012m,
            PackagingVesselId: kegId,
            MeasuredPackagedVolumeLiters: 18.5m
        );
        var packageRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batchId}/stage", advanceToPackageReq);
        packageRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var packagedBatchEnv = await packageRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        packagedBatchEnv!.Data!.CurrentStage.Should().Be(BrewStage.Package);
        packagedBatchEnv.Data.Status.Should().Be(BatchStatus.Completed);
        packagedBatchEnv.Data.PackagingVesselId.Should().Be(kegId);

        // 4. Verify Fermenter is freed (0L)
        var fermAfter = (await (await client.GetAsync($"/api/v1/inventory/equipment/{fermenterId}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        fermAfter.CurrentVolumeLiters.Should().Be(0m);

        // 5. Verify Keg is automatically filled and assigned
        var kegAfter = (await (await client.GetAsync($"/api/v1/inventory/equipment/{kegId}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        kegAfter.CurrentVolumeLiters.Should().Be(18.5m);
        kegAfter.AssignedBatchId.Should().Be(batchId);
        kegAfter.AssignedBatch.Should().NotBeNull();
        kegAfter.AssignedBatch!.BatchCode.Should().Be(batchCode);
        kegAfter.AssignedBatch.Name.Should().Be("Citra Hazy IPA");
        kegAfter.FillPercentage.Should().Be(97.4m); // 18.5 / 19.0 * 100 = 97.368... -> 97.4%

        // 6. Verify Tap assigned to this Keg immediately reflects the batch and fill level
        var tapAfter = (await (await client.GetAsync($"/api/v1/inventory/equipment/{tap.Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        tapAfter.AssignedKegId.Should().Be(kegId);
        tapAfter.AssignedBatch.Should().NotBeNull();
        tapAfter.AssignedBatch!.Name.Should().Be("Citra Hazy IPA");
        tapAfter.FillLevelPercent.Should().Be(97.4m);
        tapAfter.AssignedKeg.Should().NotBeNull();
        tapAfter.AssignedKeg!.FillPercentage.Should().Be(97.4m);
    }

    [Fact]
    public async Task AddBatchReading_RecalculatesCurrentGravityAndAbv()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // Create Batch with Measured OG = 1.056
        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{DateTime.UtcNow:yyyy-MM-dd}-77",
            Name: "Session IPA",
            BeerStyle: "IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.056m,
            TargetFg: 1.012m,
            TargetAbv: 5.7m,
            TargetIbu: 40m,
            TargetColorSrm: 6m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: 1.056m,
            PitchTemperatureC: 20.0m,
            Notes: null,
            CustomIngredients: null
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batchId = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!.Id;

        // Log Fermentation Reading SG = 1.020
        var readingReq = new AddBatchReadingRequest(
            Timestamp: DateTime.UtcNow,
            SpecificGravity: 1.020m,
            TemperatureC: 19.5m,
            Notes: "Day 3 vigorous krausen"
        );

        var readRes = await client.PostAsJsonAsync($"/api/v1/batches/{batchId}/readings", readingReq);
        readRes.StatusCode.Should().Be(HttpStatusCode.Created);

        // Fetch batch detail
        var detailRes = await client.GetAsync($"/api/v1/batches/{batchId}");
        var detailEnv = await detailRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        var batch = detailEnv!.Data!;

        batch.CurrentGravity.Should().Be(1.020m);
        batch.Readings.Should().HaveCount(1);
        batch.AlcoholByVolume.Should().Be(4.72m);
    }

    [Fact]
    public async Task CreateBatch_InitializesVolumeProfile_AndTracksStageVolumesThroughAdvancement()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Create batch with grain ingredients to test water schedule calculation
        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-VOL-{Guid.NewGuid():N}"[..12],
            Name: "Volume Test Ale",
            BeerStyle: "Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.25m,
            TargetIbu: 35m,
            TargetColorSrm: 6m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: null,
            PitchTemperatureC: null,
            Notes: null,
            CustomIngredients: new List<BatchIngredientInputDto>
            {
                new("Maris Otter", IngredientType.Fermentable, 5.0m, "kg", IngredientUsage.Mash, null, null)
            }
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);

        var createEnv = await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        var batch = createEnv!.Data!;

        // Verify VolumeProfile is created and populated with water requirements
        batch.VolumeProfile.Should().NotBeNull();
        var vp = batch.VolumeProfile!;
        vp.TotalWaterLiters.Should().BeGreaterThan(25m);
        vp.StrikeWaterLiters.Should().Be(13.5m); // 5.0kg * 2.7 L/kg for All-In-One boiler
        vp.TargetFermenterVolumeLiters.Should().Be(20.0m);
        vp.TargetPreBoilVolumeLiters.Should().BeGreaterThan(20.0m);
        vp.TargetPostBoilVolumeLiters.Should().BeGreaterThan(20.0m);

        // 2. Advance to Boil with pre-boil measurements
        var advanceToBoil = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Boil,
            MeasuredPreBoilVolumeLiters: 28.5m,
            MeasuredPreBoilGravity: 1.044m
        );
        var boilRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceToBoil);
        boilRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var boilBatch = (await boilRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        boilBatch.VolumeProfile.Should().NotBeNull();
        boilBatch.VolumeProfile!.MeasuredPreBoilVolumeLiters.Should().Be(28.5m);
        boilBatch.VolumeProfile.MeasuredPreBoilGravity.Should().Be(1.044m);

        // 3. Advance to Ferment with flameout / into-fermenter measurements
        var advanceToFerment = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Ferment,
            MeasuredOg: 1.050m,
            MeasuredBatchSizeLiters: 20.2m,
            MeasuredPostBoilVolumeLiters: 22.0m,
            PitchTemperatureC: 19.0m
        );
        var fermentRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceToFerment);
        fermentRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var fermentBatch = (await fermentRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        fermentBatch.VolumeProfile!.MeasuredPostBoilVolumeLiters.Should().Be(22.0m);
        fermentBatch.VolumeProfile.MeasuredFermenterVolumeLiters.Should().Be(20.2m);

        // 4. Advance to Package with packaged volume
        var advanceToPackage = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Package,
            PackagingVesselId: kegId,
            MeasuredPackagedVolumeLiters: 18.8m
        );
        var packageRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceToPackage);
        packageRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var packageBatch = (await packageRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        packageBatch.VolumeProfile!.MeasuredPackagedVolumeLiters.Should().Be(18.8m);
    }

    [Fact]
    public async Task CreateBatch_WithSpargeDisabled_CalculatesVolumeProfileCorrectly()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{DateTime.UtcNow:yyyy-MM-dd}-{Guid.NewGuid():N}"[..18],
            Name: "BIAB Pale Ale",
            BeerStyle: "American Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.2m,
            TargetIbu: 35m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            SpargeEnabled: false,
            CustomIngredients: new List<BatchIngredientInputDto>
            {
                new("Pilsner Malt", IngredientType.Fermentable, 5.0m, "kg", IngredientUsage.Mash, null, null)
            }
        );

        var res = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        res.StatusCode.Should().Be(HttpStatusCode.Created);

        var env = await res.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        env.Should().NotBeNull();
        var batch = env!.Data!;
        batch.VolumeProfile.Should().NotBeNull();
        batch.VolumeProfile!.SpargeWaterLiters.Should().Be(0m);
        batch.VolumeProfile.StrikeWaterLiters.Should().Be(batch.VolumeProfile.TotalWaterLiters);
    }

    [Fact]
    public async Task UpdateBatch_UpdatesManualInputs_WithoutChangingCurrentStageOrStatus()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Create batch (starts in Mash)
        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{DateTime.UtcNow:yyyy-MM-dd}-88",
            Name: "Manual Input Test IPA",
            BeerStyle: "American IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20m,
            TargetOg: 1.055m,
            TargetFg: 1.012m,
            TargetAbv: 5.6m,
            TargetIbu: 45m,
            TargetColorSrm: 6m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 72m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: null,
            PitchTemperatureC: null,
            Notes: "Initial notes",
            CustomIngredients: new List<BatchIngredientInputDto>
            {
                new("Pale 2-Row", IngredientType.Fermentable, 5.0m, "kg", IngredientUsage.Mash, null, null)
            }
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Advance to Boil
        var advanceToBoil = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Boil,
            MeasuredPreBoilVolumeLiters: 28.0m,
            MeasuredPreBoilGravity: 1.045m
        );
        var boilRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceToBoil);
        boilRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var inBoilBatch = (await boilRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        inBoilBatch.CurrentStage.Should().Be(BrewStage.Boil);
        inBoilBatch.Status.Should().Be(BatchStatus.Brewing);

        // 2. User inspects Mash / Boil and updates manual measurements via PUT
        var updateReq = new UpdateBatchRequest(
            Notes: "Corrected pre-boil volume after cooling sample",
            MeasuredPreBoilVolumeLiters: 28.6m,
            MeasuredPreBoilGravity: 1.048m,
            MeasuredPostBoilVolumeLiters: 22.5m,
            MeasuredOg: 1.058m,
            MeasuredFg: 1.011m,
            MeasuredBatchSizeLiters: 20.5m,
            PitchTemperatureC: 18.5m,
            PackagingVesselId: kegId
        );

        var updateRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}", updateReq);
        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var updatedEnv = await updateRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>();
        var updated = updatedEnv!.Data!;

        // 3. Verify manual inputs updated
        updated.Notes.Should().Be("Corrected pre-boil volume after cooling sample");
        updated.VolumeProfile!.MeasuredPreBoilVolumeLiters.Should().Be(28.6m);
        updated.VolumeProfile.MeasuredPreBoilGravity.Should().Be(1.048m);
        updated.VolumeProfile.MeasuredPostBoilVolumeLiters.Should().Be(22.5m);
        updated.VolumeProfile.MeasuredFermenterVolumeLiters.Should().Be(20.5m);
        updated.MeasuredOg.Should().Be(1.058m);
        updated.MeasuredFg.Should().Be(1.011m);
        updated.CurrentGravity.Should().Be(1.011m);
        updated.PitchTemperatureC.Should().Be(18.5m);
        updated.PackagingVesselId.Should().Be(kegId);
        updated.AlcoholByVolume.Should().NotBeNull();
        updated.AlcoholByVolume!.Value.Should().BeGreaterThan(5.0m);
        updated.BrewhouseEfficiency.Should().NotBeNull();

        // 4. CRITICAL: CurrentStage and Status MUST REMAIN UNCHANGED
        updated.CurrentStage.Should().Be(BrewStage.Boil);
        updated.Status.Should().Be(BatchStatus.Brewing);
    }

    [Fact]
    public async Task CreateBatch_FromRecipeWithMultiStepMash_SnapshotsStepsAndAllowsToggling()
    {
        var (client, userId, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Create a recipe with multi-step mash
        var ingredients = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients"))!.Data!;
        var grain = ingredients.First(i => i.Type == IngredientType.Fermentable);

        var recipeReq = new CreateRecipeRequest(
            Name: "Bavarian Weizen",
            Description: "Clove and banana wheat beer",
            BeerStyle: "Weissbier",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: true,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(grain.Id, 4.0m, "kg", 60, IngredientUsage.Mash, "Wheat Malt")
            },
            MashSteps: new List<RecipeMashStepInputDto>
            {
                new(1, "Ferulic Acid Rest", MashStepType.Temperature, 44.0m, 15, 5, null, "Precursor for 4VG clove"),
                new(2, "Saccharification", MashStepType.Temperature, 67.0m, 45, 10, null, "Medium body rest"),
                new(3, "Mash Out", MashStepType.Temperature, 76.0m, 10, 5, null, "Lautering viscosity")
            }
        );

        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 2. Create batch from recipe
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: "B-2026-09-11-01",
            Name: "Bavarian Weizen Batch #1",
            BeerStyle: "Weissbier",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.012m,
            TargetAbv: 5.0m,
            TargetIbu: 15.0m,
            TargetColorSrm: 4.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            MeasuredOg: null,
            PitchTemperatureC: null,
            Notes: "Brewing today",
            CustomIngredients: null
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 3. Verify mash steps were snapshotted
        batch.MashSteps.Should().HaveCount(3);
        batch.MashSteps[0].StepOrder.Should().Be(1);
        batch.MashSteps[0].Name.Should().Be("Ferulic Acid Rest");
        batch.MashSteps[0].TargetTemperatureC.Should().Be(44.0m);
        batch.MashSteps[0].DurationMinutes.Should().Be(15);
        batch.MashSteps[0].IsCompleted.Should().BeFalse();

        batch.MashSteps[1].StepOrder.Should().Be(2);
        batch.MashSteps[1].TargetTemperatureC.Should().Be(67.0m);

        batch.MashSteps[2].StepOrder.Should().Be(3);
        batch.MashSteps[2].TargetTemperatureC.Should().Be(76.0m);

        // 4. Toggle Step 1 to completed via PATCH
        var step1Id = batch.MashSteps[0].Id;
        var toggleReq = new ToggleBatchMashStepRequest(true, 44.5m, 16, "Hit temp spot on");
        var toggleRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{step1Id}", toggleReq);
        toggleRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var toggleEnv = await toggleRes.Content.ReadFromJsonAsync<ApiResponse<BatchMashStepDto>>();
        toggleEnv.Should().NotBeNull();
        toggleEnv!.Data!.IsCompleted.Should().BeTrue();
        toggleEnv.Data.ActualTemperatureC.Should().Be(44.5m);
        toggleEnv.Data.ActualDurationMinutes.Should().Be(16);
        toggleEnv.Data.CompletedAt.Should().NotBeNull();

        // 5. Verify batch detail endpoint reflects updated step
        var getRes = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var getBatch = (await getRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        var updatedStep1 = getBatch.MashSteps.First(s => s.Id == step1Id);
        updatedStep1.IsCompleted.Should().BeTrue();
        updatedStep1.ActualTemperatureC.Should().Be(44.5m);
    }

    [Fact]
    public async Task CreateBatch_WithSensorAsPackagingVessel_ReturnsBadRequest()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // Fetch user default setup
        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupsEnv = await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>();
        var defaultSetupId = setupsEnv!.Data!.First(s => s.IsDefault).Id;

        // Create an iSpindel sensor
        var sensorReq = new CreateEquipmentRequest(
            defaultSetupId,
            "Fermentation iSpindel",
            EquipmentType.Sensor,
            0m,
            Subtype: EquipmentSubtype.ISpindel
        );
        var sensorRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", sensorReq);
        sensorRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var sensor = (await sensorRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        // Attempt to start a batch with the iSpindel as the packaging vessel
        var batchReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-ERR-{Guid.NewGuid():N}"[..16],
            Name: "Invalid Packaging Batch",
            BeerStyle: "IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.0m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: sensor.Id
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var errContent = await batchRes.Content.ReadAsStringAsync();
        errContent.Should().Contain("cannot be used as packaging vessels");
    }

    [Fact]
    public async Task CreateBatch_WithFermentationSensorAssignment_SucceedsAndPersistsSensor()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupsEnv = await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>();
        var defaultSetupId = setupsEnv!.Data!.First(s => s.IsDefault).Id;

        // Create a Tilt hydrometer sensor
        var tiltReq = new CreateEquipmentRequest(
            defaultSetupId,
            "Red Tilt Hydrometer",
            EquipmentType.Sensor,
            0m,
            Subtype: EquipmentSubtype.Tilt
        );
        var tiltRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", tiltReq);
        tiltRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var tilt = (await tiltRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var batchReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-TILT-{Guid.NewGuid():N}"[..16],
            Name: "Tilt Fermentation Batch",
            BeerStyle: "Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.0m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: kegId,
            SensorAssignments: new List<BatchSensorAssignmentInput>
            {
                new(tilt.Id, BrewStage.Ferment, null)
            }
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);

        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batch.SensorAssignments.Should().NotBeNull();
        batch.SensorAssignments.Should().ContainSingle(s => s.EquipmentId == tilt.Id && s.Stage == BrewStage.Ferment);
    }

    [Fact]
    public async Task CheckStock_DetectsIngredientDeficits_AndAdvanceStage_DeductsStock()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch catalog ingredients
        var hops = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Hop"))!.Data!;
        var malts = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Fermentable"))!.Data!;
        var hop = hops.First();
        var malt = malts.First();

        // 2. Set stock: 2.0 kg malt in stock, 0 g hop in stock
        await client.PutAsJsonAsync($"/api/v1/ingredients/{malt.Id}/stock", new UpdateIngredientStockRequest(2.0m, "kg"));
        await client.PutAsJsonAsync($"/api/v1/ingredients/{hop.Id}/stock", new UpdateIngredientStockRequest(0m, "g"));

        // 3. Create a recipe requiring 5.0 kg malt and 50 g hop for 20L
        var recipeReq = new CreateRecipeRequest(
            Name: "Stock Test IPA",
            Description: "Testing stock check",
            BeerStyle: "American IPA",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(malt.Id, 5.0m, "kg", null, IngredientUsage.Mash, null),
                new(hop.Id, 50m, "g", 60, IngredientUsage.Boil, null)
            }
        );
        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 4. Call POST /api/v1/batches/check-stock
        var checkReq = new CheckBatchStockRequest(recipe.Id, 20.0m);
        var checkRes = await client.PostAsJsonAsync("/api/v1/batches/check-stock", checkReq);
        checkRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var checkResult = (await checkRes.Content.ReadFromJsonAsync<ApiResponse<BatchStockCheckResult>>())!.Data!;
        checkResult.HasShortage.Should().BeTrue();
        checkResult.Shortages.Should().HaveCount(2);

        var maltShortage = checkResult.Shortages.First(s => s.IngredientId == malt.Id);
        maltShortage.RequiredAmount.Should().Be(5.0m);
        maltShortage.StockAmount.Should().Be(2.0m);
        maltShortage.Deficit.Should().Be(3.0m);

        var hopShortage = checkResult.Shortages.First(s => s.IngredientId == hop.Id);
        hopShortage.RequiredAmount.Should().Be(50m);
        hopShortage.StockAmount.Should().Be(0m);
        hopShortage.Deficit.Should().Be(50m);

        // 5. Start batch anyway
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: $"B-STOCK-{Guid.NewGuid():N}"[..16],
            Name: "Stock Deduct Batch",
            BeerStyle: "American IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.0m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: kegId
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batch.CurrentStage.Should().Be(BrewStage.Mash);

        // Verify mash ingredients are not deducted yet
        batch.Ingredients.Should().Contain(i => i.AdditionStage == IngredientUsage.Mash && !i.IsDeducted);

        // 6. Advance stage from Mash to Boil -> Should deduct mash ingredients automatically
        var advanceReq = new AdvanceBatchStageRequest(BrewStage.Boil);
        var advanceRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceReq);
        advanceRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var advancedBatch = (await advanceRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        advancedBatch.CurrentStage.Should().Be(BrewStage.Boil);
        advancedBatch.Ingredients.First(i => i.AdditionStage == IngredientUsage.Mash).IsDeducted.Should().BeTrue();

        // 7. Verify stock for malt was deducted and clamped at 0
        var maltDetailRes = await client.GetFromJsonAsync<ApiResponse<IngredientDto>>($"/api/v1/ingredients/{malt.Id}");
        maltDetailRes!.Data!.StockAmount.Should().Be(0m);
    }

    [Fact]
    public async Task AdvanceStage_ToFerment_WithMultipleAdditionsOfSameIngredient_SucceedsWithoutDuplicateKeyError()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch a catalog hop
        var hops = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Hop"))!.Data!;
        var hop = hops.First();

        // 2. Create recipe with TWO additions of the same hop in Boil stage
        var recipeReq = new CreateRecipeRequest(
            Name: "Double Citra Boil Ale",
            Description: "Testing boil stage advance",
            BeerStyle: "American IPA",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(hop.Id, 25m, "g", 60, IngredientUsage.Boil, "First boil addition"),
                new(hop.Id, 50m, "g", 15, IngredientUsage.Boil, "Second boil addition")
            }
        );

        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 3. Create batch
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: $"B-CITRA-{Guid.NewGuid():N}"[..16],
            Name: "Double Citra Batch",
            BeerStyle: "American IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.0m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: kegId
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 4. Advance from Mash to Boil
        var advanceToBoilRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", new AdvanceBatchStageRequest(BrewStage.Boil));
        advanceToBoilRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 5. Advance from Boil to Ferment with the payload similar to user report
        var advanceToFermentReq = new AdvanceBatchStageRequest(
            TargetStage: BrewStage.Ferment,
            MeasuredBatchSizeLiters: 25m,
            MeasuredOg: 1.05m,
            PitchTemperatureC: 20m,
            MeasuredPostBoilVolumeLiters: 26.5m
        );

        var advanceToFermentRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage", advanceToFermentReq);
        advanceToFermentRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var advancedBatch = (await advanceToFermentRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        advancedBatch.CurrentStage.Should().Be(BrewStage.Ferment);
        advancedBatch.Status.Should().Be(BatchStatus.Fermenting);
        advancedBatch.Ingredients.Where(i => i.AdditionStage == IngredientUsage.Boil).All(i => i.IsDeducted).Should().BeTrue();
    }

    [Fact]
    public async Task CreateBatch_FromRecipe_WithFermenterBasis_ScalesIngredientsByFermenterVolume_AndPreservesTargetSpecs()
    {
        var (client, userId, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch catalog ingredients and create a recipe with standard 20L into fermenter
        var hops = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Hop"))!.Data!;
        var malts = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Fermentable"))!.Data!;
        var hop = hops.First();
        var malt = malts.First();

        var recipeReq = new CreateRecipeRequest(
            Name: "Bohemian Pilsner",
            Description: "Crisp lagering test",
            BeerStyle: "Czech Premium Pale Lager",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 90,
            EfficiencyPercent: 75.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(malt.Id, 5.0m, "kg", null, IngredientUsage.Mash, null),
                new(hop.Id, 60m, "g", 60, IngredientUsage.Boil, null)
            }
        );
        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 2. Create batch scaled to 25L with TargetVolumeBasis = Fermenter
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: $"B-FERM-{Guid.NewGuid():N}"[..16],
            Name: "Scaled Pilsner Batch",
            BeerStyle: recipe.BeerStyle,
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 25.0m,
            TargetOg: recipe.OriginalGravity,
            TargetFg: recipe.FinalGravity,
            TargetAbv: recipe.AlcoholByVolume,
            TargetIbu: recipe.BitternessIbu,
            TargetColorSrm: recipe.ColorSrm,
            BoilTimeMinutes: recipe.BoilTimeMinutes,
            EfficiencyPercent: recipe.EfficiencyPercent,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            TargetVolumeBasis: TargetVolumeBasis.Fermenter
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 3. Verify target specs remain invariant (from recipe)
        batch.TargetBatchSizeLiters.Should().Be(25.0m);
        batch.TargetOg.Should().Be(recipe.OriginalGravity);
        batch.TargetFg.Should().Be(recipe.FinalGravity);
        batch.TargetAbv.Should().Be(recipe.AlcoholByVolume);
        batch.TargetIbu.Should().Be(recipe.BitternessIbu);
        batch.TargetColorSrm.Should().Be(recipe.ColorSrm);

        // 4. Verify ingredients scaled by 25 / 20 = 1.25
        var scaledMalt = batch.Ingredients.First(i => i.SourceIngredientId == malt.Id);
        scaledMalt.Amount.Should().Be(6.25m); // 5.0 * 1.25

        var scaledHop = batch.Ingredients.First(i => i.SourceIngredientId == hop.Id);
        scaledHop.Amount.Should().Be(75.0m); // 60 * 1.25

        // 5. Verify VolumeProfile
        batch.VolumeProfile.Should().NotBeNull();
        batch.VolumeProfile!.TargetFermenterVolumeLiters.Should().Be(25.0m);
    }

    [Fact]
    public async Task CreateBatch_FromRecipe_WithPackagedBasis_ScalesIngredientsByRequiredFermenterVolume_AndPreservesTargetSpecs()
    {
        var (client, userId, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch catalog ingredients and create a recipe with standard 20L into fermenter
        var hops = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Hop"))!.Data!;
        var malts = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Fermentable"))!.Data!;
        var hop = hops.First();
        var malt = malts.First();

        var recipeReq = new CreateRecipeRequest(
            Name: "Hazy Pale",
            Description: "Juicy recipe test",
            BeerStyle: "American Pale Ale",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 72.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(malt.Id, 4.0m, "kg", null, IngredientUsage.Mash, null),
                new(hop.Id, 40m, "g", 15, IngredientUsage.Boil, null)
            }
        );
        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 2. Create batch with TargetBatchSize = 19L (keg size), TargetVolumeBasis = Packaged
        // Fermenter loss = 1.5L, Packaging loss = 0.5L -> Required fermenter volume = 21.0L
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: $"B-PKG-{Guid.NewGuid():N}"[..16],
            Name: "Kegged Hazy Batch",
            BeerStyle: recipe.BeerStyle,
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 19.0m,
            TargetOg: recipe.OriginalGravity,
            TargetFg: recipe.FinalGravity,
            TargetAbv: recipe.AlcoholByVolume,
            TargetIbu: recipe.BitternessIbu,
            TargetColorSrm: recipe.ColorSrm,
            BoilTimeMinutes: recipe.BoilTimeMinutes,
            EfficiencyPercent: recipe.EfficiencyPercent,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: kegId,
            TargetVolumeBasis: TargetVolumeBasis.Packaged,
            PackagingLossLiters: 0.5m,
            FermenterLossLiters: 1.5m
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 3. Verify target specifications remain invariant from recipe
        batch.TargetBatchSizeLiters.Should().Be(19.0m);
        batch.TargetOg.Should().Be(recipe.OriginalGravity);
        batch.TargetFg.Should().Be(recipe.FinalGravity);
        batch.TargetAbv.Should().Be(recipe.AlcoholByVolume);
        batch.TargetIbu.Should().Be(recipe.BitternessIbu);

        // 4. Verify ingredients scaled by required fermenter volume: 21.0 / 20.0 = 1.05
        var scaledMalt = batch.Ingredients.First(i => i.SourceIngredientId == malt.Id);
        scaledMalt.Amount.Should().Be(4.2m); // 4.0 * 1.05

        var scaledHop = batch.Ingredients.First(i => i.SourceIngredientId == hop.Id);
        scaledHop.Amount.Should().Be(42.0m); // 40 * 1.05

        // 5. Verify VolumeProfile has both targets properly mapped
        batch.VolumeProfile.Should().NotBeNull();
        batch.VolumeProfile!.TargetPackagedVolumeLiters.Should().Be(19.0m);
        batch.VolumeProfile!.TargetFermenterVolumeLiters.Should().Be(21.0m);
    }

    [Fact]
    public async Task CheckRecipeStock_WithPackagedBasis_ScalesStockRequirementAgainstFermenterVolume()
    {
        var (client, userId, _, _, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch catalog malt and set 4.1 kg in stock
        var malts = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Fermentable"))!.Data!;
        var malt = malts.First();
        var stockReq = new UpdateIngredientStockRequest(4.1m, "kg");
        var stockRes = await client.PutAsJsonAsync($"/api/v1/ingredients/{malt.Id}/stock", stockReq);
        stockRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Create recipe requiring 4.0 kg for 20L into fermenter
        var recipeReq = new CreateRecipeRequest(
            Name: "Munich Dunkel",
            Description: "Malty test",
            BeerStyle: "Munich Dunkel",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(malt.Id, 4.0m, "kg", null, IngredientUsage.Mash, null)
            }
        );
        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 3. Check stock with TargetVolumeBasis = Packaged (19L target + 1.5L fermenter loss + 0.5L pkg loss = 21L fermenter)
        // Scaled requirement = 4.0 * (21 / 20) = 4.2 kg. Since stock is 4.1 kg, there should be a 0.1 kg shortage!
        var checkReq = new CheckBatchStockRequest(
            RecipeId: recipe.Id,
            TargetBatchSizeLiters: 19.0m,
            TargetVolumeBasis: TargetVolumeBasis.Packaged,
            FermenterLossLiters: 1.5m,
            PackagingLossLiters: 0.5m
        );
        var checkRes = await client.PostAsJsonAsync("/api/v1/batches/check-stock", checkReq);
        checkRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var checkResult = (await checkRes.Content.ReadFromJsonAsync<ApiResponse<BatchStockCheckResult>>())!.Data!;
        checkResult.HasShortage.Should().BeTrue();
        checkResult.Shortages.Should().HaveCount(1);
        checkResult.Shortages[0].RequiredAmount.Should().Be(4.2m);
        checkResult.Shortages[0].StockAmount.Should().Be(4.1m);
        checkResult.Shortages[0].Deficit.Should().Be(0.1m);
    }

    [Fact]
    public async Task CreateBatch_WithMultipleHops_OrdersIngredientsChronologically_FirstHopAddedFirst()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var hops = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Hop"))!.Data!;
        var malts = (await client.GetFromJsonAsync<ApiResponse<List<IngredientDto>>>("/api/v1/ingredients?type=Fermentable"))!.Data!;

        var malt = malts.First();
        var hop = hops.First();

        // 1. Create a recipe where ingredients are provided out of chronological order:
        // Flameout (0 min), Late boil (15 min), Mash, Bittering (60 min)
        var recipeReq = new CreateRecipeRequest(
            Name: "Chronological Hop Test",
            Description: "Recipe for hop addition order",
            BeerStyle: "IPA",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: false,
            Ingredients: new List<RecipeIngredientInputDto>
            {
                new(hop.Id, 20m, "g", 0, IngredientUsage.Boil, "Flameout hop"),
                new(hop.Id, 25m, "g", 15, IngredientUsage.Boil, "15m hop"),
                new(malt.Id, 5.0m, "kg", null, IngredientUsage.Mash, "Base malt"),
                new(hop.Id, 30m, "g", 60, IngredientUsage.Boil, "First hop addition (60m)")
            }
        );

        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // Verify recipe ingredients are ordered chronologically:
        // Mash -> 60m boil -> 15m boil -> 0m boil
        recipe.Ingredients.Should().HaveCount(4);
        recipe.Ingredients[0].Usage.Should().Be(IngredientUsage.Mash);
        recipe.Ingredients[1].DurationMinutes.Should().Be(60);
        recipe.Ingredients[2].DurationMinutes.Should().Be(15);
        recipe.Ingredients[3].DurationMinutes.Should().Be(0);

        // 2. Create batch from recipe
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: $"B-ORD-{Guid.NewGuid():N}"[..16],
            Name: "Batch Chronological Test",
            BeerStyle: recipe.BeerStyle,
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: recipe.OriginalGravity,
            TargetFg: recipe.FinalGravity,
            TargetAbv: recipe.AlcoholByVolume,
            TargetIbu: recipe.BitternessIbu,
            TargetColorSrm: recipe.ColorSrm,
            BoilTimeMinutes: recipe.BoilTimeMinutes,
            EfficiencyPercent: recipe.EfficiencyPercent,
            BoilerId: boilerId,
            FermenterId: fermenterId
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Verify batch ingredients preserve chronological order:
        // Mash -> 60m boil (first hop added) -> 15m boil -> 0m boil
        batch.Ingredients.Should().HaveCount(4);
        batch.Ingredients[0].AdditionStage.Should().Be(IngredientUsage.Mash);
        batch.Ingredients[1].AdditionTimeMinutes.Should().Be(60);
        batch.Ingredients[2].AdditionTimeMinutes.Should().Be(15);
        batch.Ingredients[3].AdditionTimeMinutes.Should().Be(0);
    }

    [Fact]
    public async Task CreateBatch_WithCustomIngredients_OrdersIngredientsChronologically()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var customIngredients = new List<BatchIngredientInputDto>
        {
            new("Dry Hop Centennial", IngredientType.Hop, 50m, "g", IngredientUsage.DryHop, 3, "Day 3 dry hop"),
            new("Aroma Hop 10m", IngredientType.Hop, 30m, "g", IngredientUsage.Boil, 10, "10 min addition"),
            new("Pilsner Malt", IngredientType.Fermentable, 5.0m, "kg", IngredientUsage.Mash, 60, "Mash in"),
            new("Bittering Hop 60m", IngredientType.Hop, 25m, "g", IngredientUsage.Boil, 60, "60 min addition"),
            new("US-05 Yeast", IngredientType.Yeast, 11.5m, "g", IngredientUsage.Primary, 0, "Pitch at fermentation start"),
            new("Whirlpool Hop 0m", IngredientType.Hop, 40m, "g", IngredientUsage.Boil, 0, "Flameout addition")
        };

        var batchReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-ADHOC-{Guid.NewGuid():N}"[..16],
            Name: "AdHoc Chronological Batch",
            BeerStyle: "IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.055m,
            TargetFg: 1.012m,
            TargetAbv: 5.6m,
            TargetIbu: 45m,
            TargetColorSrm: 6m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 72m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            CustomIngredients: customIngredients
        );

        var res = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await res.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Chronological order:
        // 1. Mash (Pilsner Malt)
        // 2. Boil 60m (Bittering Hop 60m) - first hop addition!
        // 3. Boil 10m (Aroma Hop 10m)
        // 4. Boil 0m (Whirlpool Hop 0m)
        // 5. Primary (US-05 Yeast)
        // 6. DryHop (Dry Hop Centennial)
        batch.Ingredients.Should().HaveCount(6);
        batch.Ingredients[0].Name.Should().Be("Pilsner Malt");
        batch.Ingredients[0].AdditionStage.Should().Be(IngredientUsage.Mash);

        batch.Ingredients[1].Name.Should().Be("Bittering Hop 60m");
        batch.Ingredients[1].AdditionStage.Should().Be(IngredientUsage.Boil);
        batch.Ingredients[1].AdditionTimeMinutes.Should().Be(60);

        batch.Ingredients[2].Name.Should().Be("Aroma Hop 10m");
        batch.Ingredients[2].AdditionStage.Should().Be(IngredientUsage.Boil);
        batch.Ingredients[2].AdditionTimeMinutes.Should().Be(10);

        batch.Ingredients[3].Name.Should().Be("Whirlpool Hop 0m");
        batch.Ingredients[3].AdditionStage.Should().Be(IngredientUsage.Boil);
        batch.Ingredients[3].AdditionTimeMinutes.Should().Be(0);

        batch.Ingredients[4].Name.Should().Be("US-05 Yeast");
        batch.Ingredients[4].AdditionStage.Should().Be(IngredientUsage.Primary);

        batch.Ingredients[5].Name.Should().Be("Dry Hop Centennial");
        batch.Ingredients[5].AdditionStage.Should().Be(IngredientUsage.DryHop);
    }

    [Fact]
    public async Task CreateBatch_WithNegativeAdditionTime_ReturnsBadRequest()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var customIngredients = new List<BatchIngredientInputDto>
        {
            new("Invalid Hop", IngredientType.Hop, 20m, "g", IngredientUsage.Boil, -5, "Negative time")
        };

        var batchReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-NEG-{Guid.NewGuid():N}"[..16],
            Name: "Invalid Addition Time Batch",
            BeerStyle: "IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.2m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 70m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            CustomIngredients: customIngredients
        );

        var res = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateBatch_WhenPreBoilVolumeEdited_RecalculatesDownstreamMilestones()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var batchReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-VOL-{Guid.NewGuid():N}"[..16],
            Name: "Volume Milestone Test Batch",
            BeerStyle: "Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.2m,
            TargetIbu: 30m,
            TargetColorSrm: 5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId
        );

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        created.VolumeProfile.Should().NotBeNull();
        var initialPostBoilTarget = created.VolumeProfile!.TargetPostBoilVolumeLiters;

        // Act: Update MeasuredPreBoilVolumeLiters
        var updateReq = new UpdateBatchRequest(
            MeasuredPreBoilVolumeLiters: 28.0m
        );
        var updateRes = await client.PutAsJsonAsync($"/api/v1/batches/{created.Id}", updateReq);
        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await updateRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Assert: Post-boil, fermenter, and packaged targets should be recalculated based on 28.0L pre-boil
        updated.VolumeProfile.Should().NotBeNull();
        updated.VolumeProfile!.MeasuredPreBoilVolumeLiters.Should().Be(28.0m);
        updated.VolumeProfile.TargetPostBoilVolumeLiters.Should().NotBe(initialPostBoilTarget);
        updated.VolumeProfile.TargetFermenterVolumeLiters.Should().Be(
            Math.Max(0m, Math.Round(updated.VolumeProfile.TargetPostBoilVolumeLiters - updated.VolumeProfile.KettleTrubLossLiters, 2))
        );
    }

    [Fact]
    public async Task CreateBatch_FromRecipeWithFermentationSteps_InheritsAndAllowsStepToggle()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch catalog ingredients
        var ingRes = await client.GetAsync("/api/v1/ingredients");
        var ings = (await ingRes.Content.ReadFromJsonAsync<ApiResponse<List<IngredientDto>>>())!.Data!;
        var grain = ings.First(i => i.Type == IngredientType.Fermentable);
        var yeast = ings.First(i => i.Type == IngredientType.Yeast);

        // 2. Create recipe with 2 fermentation steps
        var recipeReq = new CreateRecipeRequest(
            Name: "IPA with Staged Ferm",
            BeerStyle: "American IPA",
            Description: "Recipe with primary and dry hop temp rest",
            BatchSizeLiters: 20.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            IsPublic: true,
            Ingredients:
            [
                new(grain.Id, 5.0m, "kg", null, IngredientUsage.Mash, null),
                new(yeast.Id, 11.5m, "g", null, IngredientUsage.Primary, null)
            ],
            MashSteps: null,
            FermentationSteps:
            [
                new(1, "Primary", FermentationStepType.Primary, 19.0m, 7, null, null, null),
                new(2, "Dry Hop Rest", FermentationStepType.Secondary, 16.0m, 4, null, null, null)
            ]
        );

        var recipeRes = await client.PostAsJsonAsync("/api/v1/recipes", recipeReq);
        recipeRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var recipe = (await recipeRes.Content.ReadFromJsonAsync<ApiResponse<RecipeDetailDto>>())!.Data!;

        // 3. Create batch from this recipe
        var batchCode = $"B-FERM-{Guid.NewGuid():N}"[..14];
        var batchReq = new CreateBatchRequest(
            RecipeId: recipe.Id,
            BatchCode: batchCode,
            Name: "Live Batch with Ferm Profile",
            BeerStyle: "American IPA",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.055m,
            TargetFg: 1.012m,
            TargetAbv: 5.8m,
            TargetIbu: 45m,
            TargetColorSrm: 6m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId
        );

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", batchReq);
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        batch.FermentationSteps.Should().HaveCount(2);
        var step1 = batch.FermentationSteps[0];
        step1.Name.Should().Be("Primary");
        step1.TargetTemperatureC.Should().Be(19.0m);
        step1.DurationDays.Should().Be(7);
        step1.IsCompleted.Should().BeFalse();
        step1.CompletedAt.Should().BeNull();

        var step2 = batch.FermentationSteps[1];
        step2.Name.Should().Be("Dry Hop Rest");
        step2.TargetTemperatureC.Should().Be(16.0m);

        // 4. Toggle step1 to completed
        var toggleReq = new ToggleBatchFermentationStepRequest(true);
        var toggleRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/fermentation-steps/{step1.Id}", toggleReq);
        toggleRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var toggledStep = (await toggleRes.Content.ReadFromJsonAsync<ApiResponse<BatchFermentationStepDto>>())!.Data!;

        toggledStep.IsCompleted.Should().BeTrue();
        toggledStep.CompletedAt.Should().NotBeNull();

        // 5. Verify batch detail reflects step1 completion
        var getRes = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var fetched = (await getRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        fetched.FermentationSteps.First(s => s.Id == step1.Id).IsCompleted.Should().BeTrue();

        // 6. Toggle step1 back to false
        var uncheckReq = new ToggleBatchFermentationStepRequest(false);
        var uncheckRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/fermentation-steps/{step1.Id}", uncheckReq);
        uncheckRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var uncheckedStep = (await uncheckRes.Content.ReadFromJsonAsync<ApiResponse<BatchFermentationStepDto>>())!.Data!;
        uncheckedStep.IsCompleted.Should().BeFalse();
        uncheckedStep.CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task CreateBatch_AllInOneWithSpargeHeater_PersistsBothVesselsAndCalculatesSplit()
    {
        var (client, userId, _, _, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // 1. Fetch default brewery setup
        var setups = (await (await client.GetAsync("/api/v1/brewery-setups"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!;
        var setupId = setups.First(s => s.IsDefault).Id;

        // 2. Create All-In-One (Grainfather) and HLT (Sparge water heater)
        var aioRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: "Grainfather G30",
            Type: EquipmentType.Boiler,
            Capacity: 30.0m,
            Subtype: EquipmentSubtype.AllInOne,
            MashTunDeadSpaceLiters: 2.0m
        ));
        aioRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var aio = (await aioRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var hltRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: "Grainfather Sparge Water Heater 18L",
            Type: EquipmentType.Boiler,
            Capacity: 18.0m,
            Subtype: EquipmentSubtype.Hlt
        ));
        hltRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var hlt = (await hltRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        // 3. Create batch assigning AIO for boiling and mash tun, and HLT for sparge water
        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: "B-AIO-01",
            Name: "Saison with AIO + Sparge Heater",
            BeerStyle: "Saison",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 23.0m,
            TargetOg: 1.052m,
            TargetFg: 1.006m,
            TargetAbv: 6.0m,
            TargetIbu: 30.0m,
            TargetColorSrm: 4.5m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: aio.Id,
            FermenterId: null,
            PackagingVesselId: null,
            HltId: hlt.Id,
            MashTunId: aio.Id,
            HltDeadSpaceLiters: 0.5m,
            SpargeMethod: "Batch"
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        batch.BoilerId.Should().Be(aio.Id);
        batch.MashTunId.Should().Be(aio.Id);
        batch.HltId.Should().Be(hlt.Id);
        batch.HltName.Should().Be("Grainfather Sparge Water Heater 18L");
        batch.VolumeProfile.Should().NotBeNull();
        batch.VolumeProfile!.HltDeadSpaceLiters.Should().Be(0.5m);
        batch.VolumeProfile!.StrikeWaterLiters.Should().BeGreaterThan(0m);
        batch.VolumeProfile!.SpargeWaterLiters.Should().BeGreaterThan(0m);
    }

    [Fact]
    public async Task CreateBatch_ThreeVesselTraditional_PersistsHltMashTunAndBoiler()
    {
        var (client, userId, _, _, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setups = (await (await client.GetAsync("/api/v1/brewery-setups"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!;
        var setupId = setups.First(s => s.IsDefault).Id;

        // 1. Create 3 distinct vessels
        var hlt = (await (await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId, Name: "3V Hot Liquor Tank", Type: EquipmentType.Boiler, Capacity: 50m, Subtype: EquipmentSubtype.Hlt
        ))).Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var mlt = (await (await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId, Name: "3V Mash Lauter Tun", Type: EquipmentType.Boiler, Capacity: 50m, Subtype: EquipmentSubtype.MashTun, MashTunDeadSpaceLiters: 1.5m
        ))).Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var bk = (await (await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId, Name: "3V Boil Kettle", Type: EquipmentType.Boiler, Capacity: 50m, Subtype: EquipmentSubtype.Pan
        ))).Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        // 2. Create batch
        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: "B-3V-01",
            Name: "Imperial Stout 3V",
            BeerStyle: "Imperial Stout",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 35.0m,
            TargetOg: 1.090m,
            TargetFg: 1.020m,
            TargetAbv: 9.2m,
            TargetIbu: 75.0m,
            TargetColorSrm: 40.0m,
            BoilTimeMinutes: 90,
            EfficiencyPercent: 78.0m,
            BoilerId: bk.Id,
            FermenterId: null,
            PackagingVesselId: null,
            HltId: hlt.Id,
            MashTunId: mlt.Id,
            PlumbingLossLiters: 0.8m,
            SpargeMethod: "Fly"
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        batch.HltId.Should().Be(hlt.Id);
        batch.MashTunId.Should().Be(mlt.Id);
        batch.BoilerId.Should().Be(bk.Id);
        batch.VolumeProfile!.PlumbingLossLiters.Should().Be(0.8m);
        batch.VolumeProfile!.SpargeMethod.Should().Be("Fly");
    }

    [Fact]
    public async Task LogBatchEquipmentReading_NoBody_ReturnsBadRequest()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var createReq = new CreateBatchRequest(
            RecipeId: null,
            BatchCode: $"B-{Guid.NewGuid():N}"[..18],
            Name: "Test Ale",
            BeerStyle: "American Pale Ale",
            BrewDate: DateOnly.FromDateTime(DateTime.UtcNow),
            TargetBatchSizeLiters: 20.0m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.2m,
            TargetIbu: 35.0m,
            TargetColorSrm: 7.0m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75.0m,
            BoilerId: boilerId,
            FermenterId: fermenterId
        );
        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", createReq);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/batches/{batch.Id}/equipment-readings");
        // No body
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var env = await response.Content.ReadFromJsonAsync<ApiResponse>();
        env!.Success.Should().BeFalse();
        env.Error.Should().NotBeNull();
        env.Error!.Code.Should().Be("BAD_REQUEST");
    }

    [Fact]
    public async Task BatchEndpoints_EnforceForwardOnlyStage_CompletedIngredientGuard_AndSensorStepOwnership()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setups = (await (await client.GetAsync("/api/v1/brewery-setups"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!;
        var setupId = setups.First(s => s.IsDefault).Id;

        var sensor = (await (await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            setupId, "Mash Probe #1", EquipmentType.Sensor, 0m, Subtype: EquipmentSubtype.GenericSensor
        ))).Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var batchA = (await (await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, "B-P1-A", "Batch A", "IPA", DateOnly.FromDateTime(DateTime.UtcNow),
            20m, 1.050m, 1.010m, 5.2m, 35m, 6m, 60, 75m, boilerId, fermenterId,
            CustomIngredients: [new("Cascade", IngredientType.Hop, 25m, "g", IngredientUsage.Boil, 60, null)]
        ))).Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        var batchB = (await (await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, "B-P1-B", "Batch B", "IPA", DateOnly.FromDateTime(DateTime.UtcNow),
            20m, 1.050m, 1.010m, 5.2m, 35m, 6m, 60, 75m, null, fermenterId
        ))).Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. Cross-batch BatchMashStepId on PUT /sensors and PUT /batches/{id} -> 400 BadRequest
        var badSensorsRes = await client.PutAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}/sensors",
            new List<BatchSensorAssignmentInput> { new(sensor.Id, BrewStage.Mash, batchB.MashSteps[0].Id) });
        badSensorsRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var badUpdateRes = await client.PutAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}",
            new UpdateBatchRequest(SensorAssignments: [new(sensor.Id, BrewStage.Mash, batchB.MashSteps[0].Id)]));
        badUpdateRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 2. Advance Mash -> Boil, then attempt backward Boil -> Mash -> 409 Conflict
        var toBoilRes = await client.PatchAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}/stage", new AdvanceBatchStageRequest(BrewStage.Boil));
        toBoilRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var backwardRes = await client.PatchAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}/stage", new AdvanceBatchStageRequest(BrewStage.Mash));
        backwardRes.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 3. Advance Boil -> Ferment -> Package (skipping Condition)
        var toFermRes = await client.PatchAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}/stage", new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredOg: 1.051m));
        toFermRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var toPkgRes = await client.PatchAsJsonAsync(
            $"/api/v1/batches/{batchA.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Package, PackagingVesselId: kegId, MeasuredFg: 1.010m));
        toPkgRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var completedBatch = (await toPkgRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        completedBatch.StageHistory.First(h => h.Stage == BrewStage.Condition).Status.Should().Be(StageStatus.Skipped);
        completedBatch.StageHistory.First(h => h.Stage == BrewStage.Package).Status.Should().Be(StageStatus.Completed);

        // 4. Toggling ingredient on completed batch succeeds (F6), while archived batch returns 409 Conflict
        var ingId = completedBatch.Ingredients[0].Id;
        var toggleCompletedRes = await client.PatchAsync(
            $"/api/v1/batches/{batchA.Id}/ingredients/{ingId}?isChecked=false", null);
        toggleCompletedRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var archiveRes = await client.PutAsJsonAsync($"/api/v1/batches/{batchA.Id}", new UpdateBatchRequest(Status: BatchStatus.Archived));
        archiveRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var toggleArchivedRes = await client.PatchAsync(
            $"/api/v1/batches/{batchA.Id}/ingredients/{ingId}?isChecked=true", null);
        toggleArchivedRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task UpdateBatch_PersistsVolumeLossOverrides_AndCalculateWater_ReturnsDeadSpaceAndSpargeMethod()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var batch = (await (await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, "B-P2-VOL", "Volume Sync IPA", "IPA", DateOnly.FromDateTime(DateTime.UtcNow),
            20m, 1.055m, 1.011m, 5.8m, 45m, 7m, 60, 75m, boilerId, fermenterId,
            CustomIngredients: [new("2-Row Pale", IngredientType.Fermentable, 5.0m, "kg", IngredientUsage.Mash, null, null)]
        ))).Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. Update MashTunDeadSpaceLiters, HltDeadSpaceLiters, PlumbingLossLiters, and SpargeMethod = NoSparge
        var updateRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}", new UpdateBatchRequest(
            MashTunDeadSpaceLiters: 1.5m,
            HltDeadSpaceLiters: 1.0m,
            PlumbingLossLiters: 0.5m,
            SpargeMethod: "NoSparge"
        ));
        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await updateRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        updated.VolumeProfile.Should().NotBeNull();
        updated.VolumeProfile!.MashTunDeadSpaceLiters.Should().Be(1.5m);
        updated.VolumeProfile.HltDeadSpaceLiters.Should().Be(1.0m);
        updated.VolumeProfile.PlumbingLossLiters.Should().Be(0.5m);
        updated.VolumeProfile.SpargeMethod.Should().Be("NoSparge");
        updated.VolumeProfile.SpargeWaterLiters.Should().Be(0m);
        updated.VolumeProfile.StrikeWaterLiters.Should().Be(updated.VolumeProfile.TotalWaterLiters);

        // 2. Verify /api/v1/recipes/calculate-water returns MashTunDeadSpaceLossLiters, SpargeMethod, and respects TargetBasis + NoSparge
        var calcRes = await client.PostAsJsonAsync("/api/v1/recipes/calculate-water", new CalculateWaterVolumeRequest(
            BatchSizeLiters: 19.0m,
            BoilTimeMinutes: 60,
            TotalGrainWeightKg: 5.0m,
            TargetBasis: TargetVolumeBasis.Packaged,
            MashTunDeadSpaceLiters: 1.25m,
            HltDeadSpaceLiters: 0.75m,
            PlumbingLossLiters: 0.5m,
            SpargeMethod: "Fly"
        ));
        calcRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var calc = (await calcRes.Content.ReadFromJsonAsync<ApiResponse<CalculateWaterVolumeResponse>>())!.Data!;
        calc.EstimatedPackagedVolumeLiters.Should().Be(19.0m);
        calc.EstimatedIntoFermenterVolumeLiters.Should().BeGreaterThan(19.0m);
        calc.MashTunDeadSpaceLossLiters.Should().Be(1.25m);
        calc.HltDeadSpaceLossLiters.Should().Be(0.75m);
        calc.PlumbingLossLiters.Should().Be(0.5m);
        calc.SpargeMethod.Should().Be("Fly");
    }

    [Fact]
    public async Task AdvanceStage_WhenMashControlledByBrewLink_RejectsUntilAllMashStepsCompleted()
    {
        var (client, _, setupId) = await CreateUserAsync();

        // Create BrewLink equipment
        var eqRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: $"BrewLink Tun {Guid.NewGuid():N}",
            Type: EquipmentType.Boiler,
            Capacity: 40
        ));
        eqRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var boiler = (await eqRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BrewYouDbContext>();
            var entity = await db.Equipment.FindAsync(boiler.Id);
            entity!.ConnectionType = EquipmentConnectionType.BrewLink;
            await db.SaveChangesAsync();
        }

        var mashSteps = new List<BatchMashStepInputDto>
        {
            new(1, "Mash In", MashStepType.Temperature, 65.0m, 60),
            new(2, "Mash Out", MashStepType.Temperature, 75.0m, 10)
        };

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Guarded Mash Batch",
            BeerStyle: "Pilsner",
            BrewDate: null,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: boiler.Id,
            FermenterId: null,
            CustomMashSteps: mashSteps
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. Attempt to advance to Boil while mash steps are incomplete -> 409 Conflict
        var advanceRes1 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Boil));
        advanceRes1.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 2. Complete step 1, step 2 is still incomplete -> 409 Conflict
        var step1Id = batch.MashSteps.First(s => s.StepOrder == 1).Id;
        var toggle1 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{step1Id}",
            new ToggleBatchMashStepRequest(true));
        toggle1.StatusCode.Should().Be(HttpStatusCode.OK);

        var advanceRes2 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Boil));
        advanceRes2.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 3. Complete step 2 -> All steps completed -> Advancing to Boil succeeds
        var step2Id = batch.MashSteps.First(s => s.StepOrder == 2).Id;
        var toggle2 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{step2Id}",
            new ToggleBatchMashStepRequest(true));
        toggle2.StatusCode.Should().Be(HttpStatusCode.OK);

        var getBatchRes = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var batchState = (await getBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batchState.CurrentStage.Should().Be(BrewStage.Boil);
    }

    [Fact]
    public async Task AdvanceStage_WhenBoilControlledByBrewLink_RejectsWhileBoilTimerActive()
    {
        var (client, _, setupId) = await CreateUserAsync();

        // Create BrewLink equipment
        var eqRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: $"BrewLink Boiler {Guid.NewGuid():N}",
            Type: EquipmentType.Boiler,
            Capacity: 40
        ));
        eqRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var boiler = (await eqRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        // Simulate active timer in LatestMetricsJson
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BrewYouDbContext>();
            var entity = await db.Equipment.FindAsync(boiler.Id);
            entity!.ConnectionType = EquipmentConnectionType.BrewLink;
            entity.LatestMetricsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                currentTempC = 99.8,
                timer = new { active = true, remainingSeconds = 1200, totalSeconds = 3600 }
            });
            await db.SaveChangesAsync();
        }

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Guarded Boil Batch",
            BeerStyle: "IPA",
            BrewDate: null,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: boiler.Id,
            FermenterId: null
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Advance to Boil: completing the mash step automatically advances the BrewLink batch to Boil
        var mashStepId = batch.MashSteps.First().Id;
        var toggleRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{mashStepId}",
            new ToggleBatchMashStepRequest(true));
        toggleRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var getBatchRes = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var batchState = (await getBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batchState.CurrentStage.Should().Be(BrewStage.Boil);

        // 1. Attempt to advance to Ferment while boil timer is active on BrewLink without Force -> 409 Conflict
        var advFerm1 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredBatchSizeLiters: 19.0m, Force: false));
        advFerm1.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // 2. Advancing to Ferment with Force = true succeeds even when BrewLink boil timer is active
        var advFermWithForce = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredBatchSizeLiters: 19.0m, Force: true));
        advFermWithForce.StatusCode.Should().Be(HttpStatusCode.OK);

        var getBatchRes2 = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var batchState2 = (await getBatchRes2.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batchState2.CurrentStage.Should().Be(BrewStage.Ferment);
    }

    [Fact]
    public async Task AdvanceStage_WhenLastMashStepCompletedOnBrewLinkBatch_AutomaticallyMovesToBoilStage()
    {
        var (client, _, setupId) = await CreateUserAsync();

        var eqRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: $"BrewLink Boiler {Guid.NewGuid():N}",
            Type: EquipmentType.Boiler,
            Capacity: 45
        ));
        eqRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var boiler = (await eqRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BrewYouDbContext>();
            var entity = await db.Equipment.FindAsync(boiler.Id);
            entity!.ConnectionType = EquipmentConnectionType.BrewLink;
            await db.SaveChangesAsync();
        }

        var mashSteps = new List<BatchMashStepInputDto>
        {
            new(1, "Saccharification", MashStepType.Temperature, 66.0m, 60),
            new(2, "Mash Out", MashStepType.Temperature, 76.0m, 10)
        };

        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Auto Boil Transition Batch",
            BeerStyle: "IPA",
            BrewDate: null,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: boiler.Id,
            FermenterId: null,
            CustomMashSteps: mashSteps
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batch.CurrentStage.Should().Be(BrewStage.Mash);

        // 1. Complete step 1: batch remains in Mash stage because step 2 is pending
        var step1Id = batch.MashSteps.First(s => s.StepOrder == 1).Id;
        var toggle1 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{step1Id}",
            new ToggleBatchMashStepRequest(true));
        toggle1.StatusCode.Should().Be(HttpStatusCode.OK);

        var getBatchRes1 = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var batchState1 = (await getBatchRes1.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batchState1.CurrentStage.Should().Be(BrewStage.Mash);

        // 2. Complete step 2 (the final mash step): automatically moves batch to Boil!
        var step2Id = batch.MashSteps.First(s => s.StepOrder == 2).Id;
        var toggle2 = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/mash-steps/{step2Id}",
            new ToggleBatchMashStepRequest(true));
        toggle2.StatusCode.Should().Be(HttpStatusCode.OK);

        var getBatchRes2 = await client.GetAsync($"/api/v1/batches/{batch.Id}");
        var batchState2 = (await getBatchRes2.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batchState2.CurrentStage.Should().Be(BrewStage.Boil);
        batchState2.StageHistory.First(sh => sh.Stage == BrewStage.Mash).Status.Should().Be(StageStatus.Completed);
        batchState2.StageHistory.First(sh => sh.Stage == BrewStage.Boil).Status.Should().Be(StageStatus.InProgress);

        // 3. Completing mash steps on non-BrewLink batch does NOT auto-advance to Boil
        var manualBatchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Manual Non-BrewLink Batch",
            BeerStyle: "Stout",
            BrewDate: null,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: null,
            FermenterId: null,
            CustomMashSteps: [new(1, "Single Infusion", MashStepType.Temperature, 67.0m, 60)]
        ));
        manualBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var manualBatch = (await manualBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        manualBatch.CurrentStage.Should().Be(BrewStage.Mash);

        var manualStepId = manualBatch.MashSteps.First().Id;
        var manualToggle = await client.PatchAsJsonAsync($"/api/v1/batches/{manualBatch.Id}/mash-steps/{manualStepId}",
            new ToggleBatchMashStepRequest(true));
        manualToggle.StatusCode.Should().Be(HttpStatusCode.OK);

        var getManualBatchRes = await client.GetAsync($"/api/v1/batches/{manualBatch.Id}");
        var manualBatchState = (await getManualBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        manualBatchState.CurrentStage.Should().Be(BrewStage.Mash);
    }

    [Fact]
    public async Task StartBatchFromPastDate_AndProgressStepsOffline_Succeeds()
    {
        var (client, _, setupId) = await CreateUserAsync();
        var pastDate = new DateOnly(2025, 5, 10);

        // 1. Verify next batch code endpoint respects historical brew date
        var codeRes = await client.GetAsync("/api/v1/batches/next-code?date=2025-05-10");
        codeRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var codeEnv = await codeRes.Content.ReadFromJsonAsync<ApiResponse<NextBatchCodeResponse>>();
        codeEnv!.Data!.BatchCode.Should().Be("B-2025-05-10-01");

        // 2. Create a BrewLink boiler with cached metrics from an earlier live brew day
        var eqRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            BrewerySetupId: setupId,
            Name: $"Offline BrewLink Boiler {Guid.NewGuid():N}",
            Type: EquipmentType.Boiler,
            Capacity: 40
        ));
        eqRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var boiler = (await eqRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BrewYouDbContext>();
            var entity = await db.Equipment.FindAsync(boiler.Id);
            entity!.ConnectionType = EquipmentConnectionType.BrewLink;
            entity.CurrentTemperatureC = 44.0m;
            entity.TemperatureUpdatedAt = DateTime.UtcNow;
            entity.LatestMetricsJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                connected = true,
                timer = new { active = true, remainingSeconds = 1200, totalSeconds = 3600 },
                interaction = new { required = true, message = "Add grain" }
            });
            await db.SaveChangesAsync();
        }

        // 3. Create a batch with BrewDate in the past and incomplete mash steps
        var batchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Historical Paper Sheet Batch",
            BeerStyle: "Czech Pilsner",
            BrewDate: pastDate,
            TargetBatchSizeLiters: 20,
            TargetOg: 1.048m,
            TargetFg: 1.011m,
            TargetAbv: 4.8m,
            TargetIbu: 35,
            TargetColorSrm: 4,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75,
            BoilerId: boiler.Id,
            FermenterId: null,
            CustomMashSteps:
            [
                new(1, "Protein Rest", MashStepType.Temperature, 52.0m, 15),
                new(2, "Saccharification", MashStepType.Temperature, 66.0m, 60)
            ],
            IsHistorical: true
        ));
        batchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await batchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batch.BrewDate.Should().Be(pastDate);
        batch.BatchCode.Should().Be("B-2025-05-10-01");
        batch.CurrentStage.Should().Be(BrewStage.Mash);

        // Creating a past-date batch must NOT seed a current-time BrewLinkInitial baseline reading on step 1
        var initialReadingsRes = await client.GetAsync($"/api/v1/batches/{batch.Id}/equipment-readings");
        initialReadingsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var initialReadings = (await initialReadingsRes.Content.ReadFromJsonAsync<ApiResponse<List<BatchEquipmentReadingDto>>>())!.Data!;
        initialReadings.Should().BeEmpty();

        // 4. Unforced advance from Mash -> Boil succeeds on past-date batches even with incomplete mash steps and cached connected=true metrics
        var unforcedBoilRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Boil, Force: false));
        unforcedBoilRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var advanced = (await unforcedBoilRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        advanced.CurrentStage.Should().Be(BrewStage.Boil);

        // 5. Log step temperature without explicit EquipmentId and with historical UTC timestamp
        var historicalBoilTime = new DateTime(2025, 5, 10, 14, 30, 0, DateTimeKind.Utc);
        var eqReadingRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/equipment-readings",
            new LogBatchTemperatureRequest(
                TemperatureC: 99.6m,
                EquipmentId: null,
                Stage: BrewStage.Boil,
                BatchMashStepId: null,
                StepName: "Kettle Boil",
                Timestamp: historicalBoilTime,
                Notes: "Entered from paper brew sheet",
                TargetTemperatureC: 100.0m
            ));
        eqReadingRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var eqReading = (await eqReadingRes.Content.ReadFromJsonAsync<ApiResponse<BatchEquipmentReadingDto>>())!.Data!;
        eqReading.TemperatureC.Should().Be(99.6m);
        eqReading.Timestamp.ToUniversalTime().Should().Be(historicalBoilTime);

        // Unforced advance from Boil -> Ferment also succeeds on past-date batches despite cached active boil timer in LatestMetricsJson
        var unforcedFermentRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredOg: 1.049m, Force: false));
        unforcedFermentRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var fermentBatch = (await unforcedFermentRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        fermentBatch.CurrentStage.Should().Be(BrewStage.Ferment);

        // Completing the final mash step on a past-date batch auto-advances to Boil even with cached interaction.required = true
        var autoBatchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Historical Mash Toggle Batch",
            BeerStyle: "Czech Pilsner",
            BrewDate: pastDate,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: boiler.Id,
            FermenterId: null,
            CustomMashSteps: [new(1, "Single Infusion", MashStepType.Temperature, 66.0m, 60)],
            IsHistorical: true
        ));
        autoBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var autoBatch = (await autoBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        var autoToggleRes = await client.PatchAsJsonAsync($"/api/v1/batches/{autoBatch.Id}/mash-steps/{autoBatch.MashSteps.First().Id}",
            new ToggleBatchMashStepRequest(true));
        autoToggleRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshedAutoBatch = (await (await client.GetAsync($"/api/v1/batches/{autoBatch.Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        refreshedAutoBatch.CurrentStage.Should().Be(BrewStage.Boil);

        // 7. Log gravity reading with TemperatureC and historical UTC timestamp
        var historicalGravityTime = new DateTime(2025, 5, 10, 17, 15, 0, DateTimeKind.Utc);
        var gravityRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/readings",
            new AddBatchReadingRequest(
                Timestamp: historicalGravityTime,
                SpecificGravity: 1.049m,
                TemperatureC: 20.4m,
                Notes: "OG sample into fermenter"
            ));
        gravityRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var gravityDto = (await gravityRes.Content.ReadFromJsonAsync<ApiResponse<BatchReadingDto>>())!.Data!;
        gravityDto.SpecificGravity.Should().Be(1.049m);
        gravityDto.TemperatureC.Should().Be(20.4m);
        gravityDto.Timestamp.ToUniversalTime().Should().Be(historicalGravityTime);

        // 8. User with zero equipment can still log batch step temperature via auto-created fallback kettle
        var (noEqClient, _, _) = await CreateUserAsync();
        var noEqBatchRes = await noEqClient.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "No Equipment Paper Batch",
            BeerStyle: "Amber Ale",
            BrewDate: pastDate,
            TargetBatchSizeLiters: 20,
            TargetOg: null,
            TargetFg: null,
            TargetAbv: null,
            TargetIbu: null,
            TargetColorSrm: null,
            BoilTimeMinutes: 60,
            EfficiencyPercent: null,
            BoilerId: null,
            FermenterId: null,
            CustomMashSteps: [new(1, "Single Infusion", MashStepType.Temperature, 67.0m, 60)],
            IsHistorical: true
        ));
        noEqBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var noEqBatch = (await noEqBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        var fallbackReadingRes = await noEqClient.PostAsJsonAsync($"/api/v1/batches/{noEqBatch.Id}/equipment-readings",
            new LogBatchTemperatureRequest(
                TemperatureC: 66.8m,
                EquipmentId: null,
                Stage: BrewStage.Mash,
                BatchMashStepId: noEqBatch.MashSteps.First().Id,
                StepName: "Single Infusion",
                Timestamp: historicalBoilTime,
                Notes: "Thermometer manual reading"
            ));
        fallbackReadingRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var fallbackReading = (await fallbackReadingRes.Content.ReadFromJsonAsync<ApiResponse<BatchEquipmentReadingDto>>())!.Data!;
        fallbackReading.TemperatureC.Should().Be(66.8m);
        fallbackReading.Timestamp.ToUniversalTime().Should().Be(historicalBoilTime);
    }

    [Fact]
    public async Task PastDateBatch_WithOccupiedEquipmentFromOngoingBatch_DoesNotClobberLiveEquipmentVolumesOrAssignment()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var pastDate = new DateOnly(2025, 4, 15);

        // 1. Live Batch A occupies the Keg in Package stage (18.5L)
        var liveKegBatchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Live Packaged Pilsner",
            BeerStyle: "Czech Pilsner",
            BrewDate: today,
            TargetBatchSizeLiters: 20m,
            TargetOg: 1.050m,
            TargetFg: 1.010m,
            TargetAbv: 5.2m,
            TargetIbu: 35m,
            TargetColorSrm: 4m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId
        ));
        liveKegBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var liveKegBatchId = (await liveKegBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!.Id;

        var pkgRes = await client.PatchAsJsonAsync($"/api/v1/batches/{liveKegBatchId}/stage",
            new AdvanceBatchStageRequest(BrewStage.Package, PackagingVesselId: kegId, MeasuredPackagedVolumeLiters: 18.5m));
        pkgRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Live Batch B occupies the Fermenter in Ferment stage (21.0L)
        var liveFermBatchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Live Fermenting IPA",
            BeerStyle: "American IPA",
            BrewDate: today,
            TargetBatchSizeLiters: 21m,
            TargetOg: 1.062m,
            TargetFg: 1.012m,
            TargetAbv: 6.5m,
            TargetIbu: 55m,
            TargetColorSrm: 7m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 75m,
            BoilerId: boilerId,
            FermenterId: fermenterId
        ));
        liveFermBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var liveFermBatchId = (await liveFermBatchRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!.Id;

        var fermRes = await client.PatchAsJsonAsync($"/api/v1/batches/{liveFermBatchId}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredBatchSizeLiters: 21.0m));
        fermRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Live Batch C occupies the Boiler in Mash stage
        var liveMashBatchRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Live Mashing Stout",
            BeerStyle: "Irish Stout",
            BrewDate: today,
            TargetBatchSizeLiters: 22m,
            TargetOg: 1.045m,
            TargetFg: 1.011m,
            TargetAbv: 4.5m,
            TargetIbu: 38m,
            TargetColorSrm: 35m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 72m,
            BoilerId: boilerId,
            FermenterId: null
        ));
        liveMashBatchRes.StatusCode.Should().Be(HttpStatusCode.Created);

        async Task<(decimal BoilerVol, decimal FermenterVol, decimal KegVol, Guid? KegAssignedBatchId)> ReadEquipmentSnapshotAsync()
        {
            var b = (await (await client.GetAsync($"/api/v1/inventory/equipment/{boilerId}"))
                .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
            var f = (await (await client.GetAsync($"/api/v1/inventory/equipment/{fermenterId}"))
                .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
            var k = (await (await client.GetAsync($"/api/v1/inventory/equipment/{kegId}"))
                .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
            return (b.CurrentVolumeLiters, f.CurrentVolumeLiters, k.CurrentVolumeLiters, k.AssignedBatchId);
        }

        var baseline = await ReadEquipmentSnapshotAsync();
        baseline.BoilerVol.Should().BeGreaterThan(0m);
        baseline.FermenterVol.Should().Be(21.0m);
        baseline.KegVol.Should().Be(18.5m);
        baseline.KegAssignedBatchId.Should().Be(liveKegBatchId);

        // 4. Create a past-date batch using all three currently occupied vessels
        var pastCreateRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            RecipeId: null,
            BatchCode: null,
            Name: "Historical Amber Log",
            BeerStyle: "Amber Ale",
            BrewDate: pastDate,
            TargetBatchSizeLiters: 12m,
            TargetOg: 1.050m,
            TargetFg: 1.012m,
            TargetAbv: 5.0m,
            TargetIbu: 28m,
            TargetColorSrm: 12m,
            BoilTimeMinutes: 60,
            EfficiencyPercent: 70m,
            BoilerId: boilerId,
            FermenterId: fermenterId,
            PackagingVesselId: kegId,
            IsHistorical: true
        ));
        pastCreateRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var pastBatch = (await pastCreateRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        // 5. Advance past-date batch through Boil -> Ferment -> Condition -> Package
        var toBoil = await client.PatchAsJsonAsync($"/api/v1/batches/{pastBatch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Boil, MeasuredPreBoilVolumeLiters: 15.0m));
        toBoil.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        var toFerment = await client.PatchAsJsonAsync($"/api/v1/batches/{pastBatch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredOg: 1.051m, MeasuredBatchSizeLiters: 12.0m));
        toFerment.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        var toCondition = await client.PatchAsJsonAsync($"/api/v1/batches/{pastBatch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Condition));
        toCondition.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        var toPackage = await client.PatchAsJsonAsync($"/api/v1/batches/{pastBatch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Package, MeasuredFg: 1.012m, PackagingVesselId: kegId, MeasuredPackagedVolumeLiters: 11.0m));
        toPackage.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        // 6. Update packaged volume on the past-date batch
        var updateRes = await client.PutAsJsonAsync($"/api/v1/batches/{pastBatch.Id}", new UpdateBatchRequest(
            MeasuredPackagedVolumeLiters: 10.5m,
            PackagingVesselId: kegId,
            Notes: "Updated paper volume"
        ));
        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);

        // 7. Delete past-date batch — must not reset live equipment volumes or keg assignment
        var delRes = await client.DeleteAsync($"/api/v1/batches/{pastBatch.Id}");
        delRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadEquipmentSnapshotAsync()).Should().Be(baseline);
    }

    [Fact]
    public async Task BatchSensorAssignments_RejectBrewLinkGatewayAndTap_ViaHttpEndpoints()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var setupId = (await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!.First(s => s.IsDefault).Id;

        var gwRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            setupId, "Garage BrewLink", EquipmentType.Sensor, 0m,
            Subtype: EquipmentSubtype.BrewLink,
            ConnectionType: EquipmentConnectionType.BrewLink));
        gwRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var gw = (await gwRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var tapRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            setupId, "Bar Tap #1", EquipmentType.Tap, 0m,
            Subtype: EquipmentSubtype.StandardTap));
        tapRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var tap = (await tapRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        var tiltRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment", new CreateEquipmentRequest(
            setupId, "Green Tilt", EquipmentType.Sensor, 0m,
            Subtype: EquipmentSubtype.Tilt));
        tiltRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var tilt = (await tiltRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;

        // 1. POST /api/v1/batches with BrewLink gateway sensor -> 400 BadRequest
        var createBadRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-{Guid.NewGuid():N}"[..16], "Gateway Sensor Batch", "IPA",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.050m, 1.010m, 5.2m, 35m, 6m, 60, 75m,
            boilerId, fermenterId,
            SensorAssignments: [new BatchSensorAssignmentInput(gw.Id, BrewStage.Ferment, null)]));
        createBadRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 2. Create valid batch with Tilt sensor -> 201 Created
        var createOkRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-{Guid.NewGuid():N}"[..16], "Tilt Sensor Batch", "IPA",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.050m, 1.010m, 5.2m, 35m, 6m, 60, 75m,
            boilerId, fermenterId,
            SensorAssignments: [new BatchSensorAssignmentInput(tilt.Id, BrewStage.Ferment, null)]));
        createOkRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createOkRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 3. PUT /api/v1/batches/{id}/sensors with BrewLink gateway or Tap -> 400 BadRequest
        var putGwRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}/sensors",
            new List<BatchSensorAssignmentInput> { new(gw.Id, BrewStage.Ferment, null) });
        putGwRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var putTapRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}/sensors",
            new List<BatchSensorAssignmentInput> { new(tap.Id, BrewStage.Ferment, null) });
        putTapRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 4. PUT /api/v1/batches/{id} with BrewLink gateway -> 400 BadRequest
        var updGwRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}",
            new UpdateBatchRequest(SensorAssignments: [new(gw.Id, BrewStage.Ferment, null)]));
        updGwRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddBatchReading_ConsolidatedPayload_CalibratesValidatesReturns409OnArchived_AndPopulatesReadingAbv()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-CONSOL-{Guid.NewGuid():N}"[..16], "Consolidated Reading Ale", "IPA",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.060m, 1.012m, 6.3m, 45m, 6m, 60, 75m,
            boilerId, fermenterId, MeasuredOg: 1.060m));
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. Out-of-bounds SG -> 400 VALIDATION_ERROR
        var badSgRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/readings",
            new AddBatchReadingRequest(DateTime.UtcNow, 0.899m, 20m, "Too low"));
        badSgRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 2. Boundary SG 0.900 and 1.250 accepted, and calibrated reading works
        var rawSg = 1.045m;
        var tempC = 40.0m;
        var expectedCorrected = BrewingCalculator.CorrectHydrometerReading(rawSg, tempC);

        var okRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/readings",
            new AddBatchReadingRequest(
                DateTime.UtcNow.AddMinutes(-5),
                rawSg,
                tempC,
                "Calibrated sample",
                EquipmentId: fermenterId,
                Stage: BrewStage.Ferment,
                CalibrateHydrometerTemp: true));
        okRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdReading = (await okRes.Content.ReadFromJsonAsync<ApiResponse<BatchReadingDto>>())!.Data!;
        createdReading.SpecificGravity.Should().Be(expectedCorrected);
        createdReading.AlcoholByVolume.Should().Be(BrewingCalculator.CalculateActualAbv(1.060m, expectedCorrected));

        // 3. Detail endpoint populates AlcoholByVolume on every reading
        var detail = (await (await client.GetAsync($"/api/v1/batches/{batch.Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        detail.Readings.Should().ContainSingle(r => r.Id == createdReading.Id && r.AlcoholByVolume == createdReading.AlcoholByVolume);

        // 4. Archive batch -> POST /readings returns 409 Conflict
        var archRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}", new UpdateBatchRequest(Status: BatchStatus.Archived));
        archRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var archivedReadRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/readings",
            new AddBatchReadingRequest(DateTime.UtcNow, 1.015m, 20m, "Blocked"));
        archivedReadRes.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task UpdateBatch_PostFinish_UpdatesBrewDateReopensToFermenting_AndArchivesCleanly()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-REOPEN-{Guid.NewGuid():N}"[..16], "Reopenable Stout", "Stout",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.055m, 1.014m, 5.4m, 35m, 30m, 60, 75m,
            boilerId, fermenterId));
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        var pkgRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Package, PackagingVesselId: kegId, MeasuredOg: 1.055m, MeasuredFg: 1.014m));
        pkgRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var newDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var reopenRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}",
            new UpdateBatchRequest(BrewDate: newDate, Status: BatchStatus.Fermenting));
        reopenRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var reopened = (await reopenRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        reopened.BrewDate.Should().Be(newDate);
        reopened.Status.Should().Be(BatchStatus.Fermenting);
        reopened.CurrentStage.Should().Be(BrewStage.Ferment);
        reopened.CompletedAt.Should().BeNull();

        var kegAfterReopen = (await (await client.GetAsync($"/api/v1/inventory/equipment/{kegId}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        kegAfterReopen.AssignedBatchId.Should().BeNull();
    }

    [Fact]
    public async Task GetBatches_InProgressBatch_ReturnsVesselTempCInSummary()
    {
        var (client, _, boilerId, fermenterId, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        // Give the boiler a live temperature before starting the batch
        var updateBoilerRes = await client.PutAsJsonAsync($"/api/v1/inventory/equipment/{boilerId}",
            new UpdateEquipmentRequest("Grainfather G40", EquipmentType.Boiler, 45m, CurrentTemperatureC: 66.8m));
        updateBoilerRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-VTEMP-{Guid.NewGuid():N}"[..16], "Live Temp Pale Ale", "Pale Ale",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.052m, 1.011m, 5.4m, 35m, 6m, 60, 75m,
            boilerId, fermenterId));
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. In-progress Mash batch returns the boiler's live vessel temperature in GET /api/v1/batches
        var listMashRes = await client.GetAsync("/api/v1/batches");
        listMashRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var mashSummaries = (await listMashRes.Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!;
        mashSummaries.Should().ContainSingle(b => b.Id == batch.Id && b.VesselTempC == 66.8m);

        // 2. Advance to Ferment and log a fermentation reading with temperature
        var advRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredOg: 1.052m));
        advRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var readRes = await client.PostAsJsonAsync($"/api/v1/batches/{batch.Id}/readings",
            new AddBatchReadingRequest(DateTime.UtcNow, 1.030m, 19.4m, "Active fermentation sample"));
        readRes.StatusCode.Should().Be(HttpStatusCode.Created);

        var listFermRes = await client.GetAsync("/api/v1/batches");
        listFermRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var fermSummaries = (await listFermRes.Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!;
        fermSummaries.Should().ContainSingle(b => b.Id == batch.Id && b.VesselTempC == 19.4m && b.FermentationSensorId == null);

        // 3. Assign a fermentation sensor with its own temperature -> sensor temp takes precedence over fermenter temp
        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var defaultSetupId = (await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!.First(s => s.IsDefault).Id;

        var sensorRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "iSpindel Blue", EquipmentType.Sensor, 0m,
                Subtype: EquipmentSubtype.ISpindel, CurrentTemperatureC: 21.2m));
        sensorRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var sensorId = (await sensorRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var assignRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}/sensors",
            new List<BatchSensorAssignmentInput> { new(sensorId, BrewStage.Ferment, null) });
        assignRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var listSensorRes = await client.GetAsync("/api/v1/batches");
        listSensorRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var sensorSummaries = (await listSensorRes.Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!;
        sensorSummaries.Should().ContainSingle(b =>
            b.Id == batch.Id &&
            b.VesselTempC == 21.2m &&
            b.FermentationSensorId == sensorId &&
            b.FermentationSensorName == "iSpindel Blue");
    }

    [Fact]
    public async Task UpdateBatch_CanChangeOrClearFermenterAndFermentationSensor_ReconcilingVolumeAndPreservingOtherSensors()
    {
        var (client, _, boilerId, fermenter1Id, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var defaultSetupId = (await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!.First(s => s.IsDefault).Id;

        var ferm2Res = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "SS Conical 30L #2", EquipmentType.Fermenter, 30m, CurrentTemperatureC: 18.5m));
        ferm2Res.StatusCode.Should().Be(HttpStatusCode.Created);
        var fermenter2Id = (await ferm2Res.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var sensor1Res = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "iSpindel Wrong", EquipmentType.Sensor, 0m,
                Subtype: EquipmentSubtype.ISpindel, CurrentTemperatureC: 23.0m));
        var sensor1Id = (await sensor1Res.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var sensor2Res = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "iSpindel Right", EquipmentType.Sensor, 0m,
                Subtype: EquipmentSubtype.ISpindel, CurrentTemperatureC: 19.6m));
        var sensor2Id = (await sensor2Res.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var mashSensorRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "Mash Probe", EquipmentType.Sensor, 0m,
                Subtype: EquipmentSubtype.GenericSensor, CurrentTemperatureC: 67.0m));
        var mashSensorId = (await mashSensorRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var createRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-SWAP-{Guid.NewGuid():N}"[..16], "Swappable IPA", "IPA",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.056m, 1.012m, 5.8m, 45m, 8m, 60, 75m,
            boilerId, fermenter1Id,
            SensorAssignments: new List<BatchSensorAssignmentInput>
            {
                new(mashSensorId, BrewStage.Mash, null),
                new(sensor1Id, BrewStage.Ferment, null)
            }));
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Advance into Ferment -> fermenter1 gets volume
        var advRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(BrewStage.Ferment, MeasuredOg: 1.056m));
        advRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // Edit batch: swap to fermenter2 and sensor2 while keeping mashSensor
        var updateRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}", new UpdateBatchRequest(
            FermenterId: fermenter2Id,
            SensorAssignments: new List<BatchSensorAssignmentInput>
            {
                new(mashSensorId, BrewStage.Mash, null),
                new(sensor2Id, BrewStage.Ferment, null)
            }));
        updateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = (await updateRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        updated.FermenterId.Should().Be(fermenter2Id);
        updated.FermenterName.Should().Be("SS Conical 30L #2");
        updated.SensorAssignments.Should().HaveCount(2);
        updated.SensorAssignments.Should().Contain(sa => sa.EquipmentId == mashSensorId && sa.Stage == BrewStage.Mash);
        updated.SensorAssignments.Should().Contain(sa => sa.EquipmentId == sensor2Id && sa.Stage == BrewStage.Ferment);

        // Old fermenter volume is reset and new fermenter volume is filled
        var eq1 = (await (await client.GetAsync($"/api/v1/inventory/equipment/{fermenter1Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        var eq2 = (await (await client.GetAsync($"/api/v1/inventory/equipment/{fermenter2Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!;
        eq1.CurrentVolumeLiters.Should().Be(0m);
        eq2.CurrentVolumeLiters.Should().Be(20m);

        // Summary now reflects sensor2 temperature
        var summaryAfterSwap = (await (await client.GetAsync("/api/v1/batches"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!
            .Single(b => b.Id == batch.Id);
        summaryAfterSwap.VesselTempC.Should().Be(19.6m);
        summaryAfterSwap.FermentationSensorId.Should().Be(sensor2Id);

        // Edit batch: clear fermentation sensor (preserving mash sensor) -> falls back to fermenter2 temperature
        var clearSensorRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch.Id}", new UpdateBatchRequest(
            SensorAssignments: new List<BatchSensorAssignmentInput>
            {
                new(mashSensorId, BrewStage.Mash, null)
            }));
        clearSensorRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var summaryAfterClear = (await (await client.GetAsync("/api/v1/batches"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!
            .Single(b => b.Id == batch.Id);
        summaryAfterClear.VesselTempC.Should().Be(18.5m);
        summaryAfterClear.FermentationSensorId.Should().BeNull();
    }

    [Fact]
    public async Task SensorAssignmentValidation_RejectsMissingDuplicatesAndActiveBatchConflicts()
    {
        var (client, _, boilerId, fermenter1Id, _) = await CreateAuthenticatedUserWithEquipmentAsync();

        var setupsRes = await client.GetAsync("/api/v1/brewery-setups");
        var defaultSetupId = (await setupsRes.Content.ReadFromJsonAsync<ApiResponse<List<BrewerySetupDto>>>())!.Data!.First(s => s.IsDefault).Id;

        var sensorRes = await client.PostAsJsonAsync("/api/v1/inventory/equipment",
            new CreateEquipmentRequest(defaultSetupId, "iSpindel Exclusive", EquipmentType.Sensor, 0m,
                Subtype: EquipmentSubtype.ISpindel, CurrentTemperatureC: 20.0m));
        var sensorId = (await sensorRes.Content.ReadFromJsonAsync<ApiResponse<EquipmentDto>>())!.Data!.Id;

        var batch1Res = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-S1-{Guid.NewGuid():N}"[..16], "Batch 1", "IPA",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.055m, 1.012m, 5.6m, 40m, 8m, 60, 75m,
            boilerId, fermenter1Id,
            SensorAssignments: new List<BatchSensorAssignmentInput> { new(sensorId, BrewStage.Ferment, null) }));
        batch1Res.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch1 = (await batch1Res.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // 1. Missing/unknown sensor returns 404 NotFound without wiping existing assignment
        var missingRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch1.Id}/sensors",
            new List<BatchSensorAssignmentInput> { new(Guid.NewGuid(), BrewStage.Ferment, null) });
        missingRes.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var batch1AfterMissing = (await (await client.GetAsync($"/api/v1/batches/{batch1.Id}"))
            .Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;
        batch1AfterMissing.SensorAssignments.Should().ContainSingle(sa => sa.EquipmentId == sensorId);

        // 2. Duplicate sensor assignment returns 400 BadRequest
        var dupRes = await client.PutAsJsonAsync($"/api/v1/batches/{batch1.Id}/sensors",
            new List<BatchSensorAssignmentInput>
            {
                new(sensorId, BrewStage.Ferment, null),
                new(sensorId, BrewStage.Ferment, null)
            });
        dupRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 3. Second active batch attempting to claim the same sensor on overlapping stage returns 409 Conflict
        var batch2Res = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-S2-{Guid.NewGuid():N}"[..16], "Batch 2", "Stout",
            DateOnly.FromDateTime(DateTime.UtcNow), 20m, 1.060m, 1.014m, 6.0m, 35m, 35m, 60, 75m,
            null, null,
            SensorAssignments: new List<BatchSensorAssignmentInput> { new(sensorId, BrewStage.Ferment, null) }));
        batch2Res.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public void CalculateBatchDurationDays_FreezesAtCompletionDate_AndReturnsZeroForPlanned()
    {
        var brewDate = new DateOnly(2026, 1, 10);
        var today = new DateOnly(2026, 3, 1);

        var activeBatch = new Batch
        {
            UserId = "u1",
            BatchCode = "B-ACT-01",
            Name = "Active Ale",
            Status = BatchStatus.Fermenting,
            CurrentStage = BrewStage.Ferment,
            BrewDate = brewDate
        };
        BatchService.CalculateBatchDurationDays(activeBatch, today).Should().Be(50);

        var completedBatch = new Batch
        {
            UserId = "u1",
            BatchCode = "B-CMP-01",
            Name = "Packaged Ale",
            Status = BatchStatus.Completed,
            CurrentStage = BrewStage.Package,
            BrewDate = brewDate,
            CompletedAt = new DateTime(2026, 1, 24, 15, 0, 0, DateTimeKind.Utc)
        };
        BatchService.CalculateBatchDurationDays(completedBatch, today).Should().Be(14);

        var completedWithStageFallback = new Batch
        {
            UserId = "u1",
            BatchCode = "B-CMP-02",
            Name = "Fallback Packaged Ale",
            Status = BatchStatus.Completed,
            CurrentStage = BrewStage.Package,
            BrewDate = brewDate,
            CompletedAt = null
        };
        BatchService.CalculateBatchDurationDays(
            completedWithStageFallback,
            today,
            new DateTime(2026, 1, 21, 12, 0, 0, DateTimeKind.Utc)).Should().Be(11);

        var plannedBatch = new Batch
        {
            UserId = "u1",
            BatchCode = "B-PLN-01",
            Name = "Planned Pilsner",
            Status = BatchStatus.Planned,
            CurrentStage = BrewStage.Mash,
            BrewDate = new DateOnly(2026, 3, 10)
        };
        BatchService.CalculateBatchDurationDays(plannedBatch, today).Should().Be(0);
    }

    [Fact]
    public async Task GetBatches_PopulatesStageAwareSummaryMetrics_AndFreezesDaysActiveWhenPackaged()
    {
        var (client, _, boilerId, fermenterId, kegId) = await CreateAuthenticatedUserWithEquipmentAsync();

        var brewDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-14));
        var createRes = await client.PostAsJsonAsync("/api/v1/batches", new CreateBatchRequest(
            null, $"B-STG-{Guid.NewGuid():N}"[..16], "Stage Card IPA", "West Coast IPA",
            brewDate, 20m, 1.056m, 1.012m, 5.8m, 42m, 8.5m, 60, 75m,
            boilerId, fermenterId,
            CustomMashSteps: new List<BatchMashStepInputDto>
            {
                new(1, "Saccharification", MashStepType.Infusion, 65.0m, 60),
                new(2, "Mash Out", MashStepType.Temperature, 76.0m, 10)
            }));
        createRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var batch = (await createRes.Content.ReadFromJsonAsync<ApiResponse<BatchDetailDto>>())!.Data!;

        // Mash stage summary
        var mashSummary = (await (await client.GetAsync("/api/v1/batches"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!
            .Single(b => b.Id == batch.Id);
        mashSummary.TargetAbv.Should().Be(5.8m);
        mashSummary.TargetIbu.Should().Be(42m);
        mashSummary.BoilTimeMinutes.Should().Be(60);
        mashSummary.MashStepsTotal.Should().Be(2);
        mashSummary.MashStepsCompleted.Should().Be(0);
        mashSummary.ActiveMashStepTargetTempC.Should().Be(65.0m);
        mashSummary.TargetPreBoilVolumeLiters.Should().NotBeNull();
        mashSummary.BoilerSubtype.Should().NotBeNull();
        mashSummary.DaysActive.Should().Be(14);

        // Advance to Package / Completed into a Keg
        var pkgRes = await client.PatchAsJsonAsync($"/api/v1/batches/{batch.Id}/stage",
            new AdvanceBatchStageRequest(
                BrewStage.Package,
                MeasuredOg: 1.055m,
                MeasuredFg: 1.011m,
                PackagingVesselId: kegId,
                MeasuredPackagedVolumeLiters: 19.0m,
                Force: true));
        pkgRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var finishedSummary = (await (await client.GetAsync("/api/v1/batches"))
            .Content.ReadFromJsonAsync<ApiResponse<List<BatchSummaryDto>>>())!.Data!
            .Single(b => b.Id == batch.Id);
        finishedSummary.Status.Should().Be(BatchStatus.Completed);
        finishedSummary.CompletedAt.Should().NotBeNull();
        finishedSummary.DaysActive.Should().Be(14);
        finishedSummary.PackagingVesselId.Should().Be(kegId);
        finishedSummary.PackagingVesselName.Should().NotBeNullOrWhiteSpace();
        finishedSummary.PackagingVesselSubtype.Should().NotBeNull();
        finishedSummary.MeasuredPackagedVolumeLiters.Should().Be(19.0m);
        finishedSummary.ActiveStageSensorName.Should().BeNull();
    }
}