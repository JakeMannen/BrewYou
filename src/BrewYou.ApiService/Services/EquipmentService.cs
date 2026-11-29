using BrewYou.ApiService.Backup.Security;
using BrewYou.ApiService.Common;
using BrewYou.ApiService.Data;
using BrewYou.ApiService.Data.Entities;
using BrewYou.ApiService.Endpoints;
using BrewYou.ApiService.Services.Labels;
using BrewYou.ApiService.Services.Telemetry;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BrewYou.ApiService.Services;

public class EquipmentService : IEquipmentService
{
    private static readonly Regex MultipleWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private const decimal GallonsToLitersFactor = 3.785411784m;
    internal const int MaxEquipmentPerUser = 100;

    private readonly BrewYouDbContext _db;
    private readonly ILogger<EquipmentService> _logger;
    private readonly IDataProtector? _protector;
    private readonly IDataProtector? _displayProtector;
    private readonly ILabelImageProcessor? _imageProcessor;
    private readonly IMemoryCache? _cache;
    private readonly ILabelUrlSigner? _urlSigner;
    private readonly IBrewLinkService? _brewLinkService;
    private readonly ITelemetryBroadcastService? _broadcastService;

    public EquipmentService(
        BrewYouDbContext db,
        ILogger<EquipmentService> logger,
        IDataProtectionProvider? dataProtectionProvider = null,
        ILabelImageProcessor? imageProcessor = null,
        IMemoryCache? cache = null,
        ILabelUrlSigner? urlSigner = null,
        IBrewLinkService? brewLinkService = null,
        ITelemetryBroadcastService? broadcastService = null)
    {
        _db = db;
        _logger = logger;
        _protector = dataProtectionProvider?.CreateProtector("BrewYou.MqttCredentials");
        _displayProtector = dataProtectionProvider?.CreateProtector("BrewYou.TapDisplay");
        _imageProcessor = imageProcessor;
        _cache = cache;
        _urlSigner = urlSigner;
        _brewLinkService = brewLinkService;
        _broadcastService = broadcastService;
    }

    public async Task<(List<EquipmentDto> Items, PaginationMeta Pagination)> GetEquipmentListAsync(
        string userId, Guid? setupId, EquipmentType? type, string? search, int page, int limit)
    {
        var userUnit = await GetUserPreferredUnitAsync(userId);

        var query = _db.Equipment.AsNoTracking()
            .Include(e => e.AssignedBatch)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .Where(e => (e.BrewerySetup != null && (e.BrewerySetup.UserId == userId || e.BrewerySetup.Members.Any(m => m.UserId == userId))) ||
                        (e.BrewerySetup == null && e.UserId == userId));

        if (setupId.HasValue)
        {
            query = query.Where(e => e.BrewerySetupId == setupId.Value);
        }

        if (type.HasValue)
        {
            query = query.Where(e => e.Type == type.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var rawTerm = search.Trim();
            if (_db.Database.IsInMemory())
            {
                query = query.Where(e =>
                    e.Name.Contains(rawTerm, StringComparison.OrdinalIgnoreCase) ||
                    (e.Description != null && e.Description.Contains(rawTerm, StringComparison.OrdinalIgnoreCase)));
            }
            else
            {
                var term = EscapeLikePattern(rawTerm);
                query = query.Where(e =>
                    EF.Functions.ILike(e.Name, $"%{term}%", @"\") ||
                    (e.Description != null && EF.Functions.ILike(e.Description, $"%{term}%", @"\")));
            }
        }

        var total = await query.CountAsync();
        page = Math.Max(1, page);
        limit = Math.Clamp(limit, 1, 100);
        var totalPages = (int)Math.Ceiling(total / (double)limit);

        var entities = await query
            .OrderBy(e => e.Name)
            .ThenByDescending(e => e.CreatedAt)
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToListAsync();

        var items = entities.Select(e =>
        {
            var isOwner = EquipmentAccessHelper.IsOwner(e, userId);
            return ToDto(e, isOwner);
        }).ToList();

        var pagination = new PaginationMeta(page, limit, total, totalPages);
        return (items, pagination);
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment)> GetEquipmentByIdAsync(Guid id, string userId)
    {
        var entity = await _db.Equipment.AsNoTracking()
            .Include(e => e.AssignedBatch)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == id &&
                ((e.BrewerySetup != null && (e.BrewerySetup.UserId == userId || e.BrewerySetup.Members.Any(m => m.UserId == userId))) ||
                 (e.BrewerySetup == null && e.UserId == userId)));

        if (entity == null)
        {
            return (EquipmentAccessResult.NotFound, null);
        }

        var isOwner = EquipmentAccessHelper.IsOwner(entity, userId);
        return (EquipmentAccessResult.Success, ToDto(entity, isOwner));
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> CreateEquipmentAsync(
        CreateEquipmentRequest request, string userId)
    {
        var count = await _db.Equipment.CountAsync(e => e.UserId == userId);
        if (count >= MaxEquipmentPerUser)
        {
            return (EquipmentAccessResult.QuotaExceeded, null, $"Equipment inventory limit reached (max {MaxEquipmentPerUser} items).");
        }

        BrewerySetup? targetSetup;
        bool isSetupOwner;
        var targetSetupId = request.BrewerySetupId;
        if (targetSetupId == Guid.Empty)
        {
            targetSetup = await _db.BrewerySetups
                .Include(s => s.Members)
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => s.IsDefault)
                .ThenBy(s => s.CreatedAt)
                .FirstOrDefaultAsync();

            if (targetSetup == null)
            {
                var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
                var defaultName = BrewerySetupService.GetDefaultBreweryName(user?.PreferredLanguage);

                targetSetup = new BrewerySetup
                {
                    UserId = userId,
                    Name = defaultName,
                    IsDefault = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                _db.BrewerySetups.Add(targetSetup);
                await _db.SaveChangesAsync();
                _logger.LogInformation("Auto-provisioned default {DefaultName} setup for user {UserId} during equipment creation", defaultName, userId);
            }

            targetSetupId = targetSetup.Id;
            isSetupOwner = true;
        }
        else
        {
            targetSetup = await _db.BrewerySetups
                .Include(s => s.Members)
                .FirstOrDefaultAsync(s => s.Id == targetSetupId && (s.UserId == userId || s.Members.Any(m => m.UserId == userId)));

            if (targetSetup == null)
            {
                return (EquipmentAccessResult.NotFound, null, "Brewery setup not found.");
            }

            isSetupOwner = EquipmentAccessHelper.IsSetupOwner(targetSetup, userId);
            var isBrewer = targetSetup.Members.Any(m => m.UserId == userId && m.Role == BreweryRole.Brewer);
            if (!isSetupOwner && !isBrewer)
            {
                return (EquipmentAccessResult.Forbidden, null, "Viewers cannot create equipment.");
            }
        }

        var normalizedName = NormalizeEquipmentName(request.Name);
        var nameLower = normalizedName.ToLower();
        var isDuplicate = await _db.Equipment.AnyAsync(e =>
            e.BrewerySetupId == targetSetupId &&
            e.Name.ToLower() == nameLower);

        if (isDuplicate)
        {
            return (EquipmentAccessResult.DuplicateName, null, "An equipment item with this name already exists in this brewery setup.");
        }

        var userUnit = await GetUserPreferredUnitAsync(userId);
        var inputUnit = request.Unit ?? userUnit;
        var isSensorOrTap = request.Type is EquipmentType.Sensor or EquipmentType.Tap;
        var capacity = isSensorOrTap ? 0.0m : request.Capacity;
        var capacityLiters = isSensorOrTap ? 0.0m : ToLiters(capacity, inputUnit);
        var subtype = ResolveDefaultSubtype(request.Type, request.Subtype);
        var currentVolume = isSensorOrTap ? 0.0m : (request.CurrentVolume ?? 0.0m);
        var currentVolumeLiters = isSensorOrTap ? 0.0m : ToLiters(currentVolume, inputUnit);

        decimal? boilOffRate = isSensorOrTap ? null : request.BoilOffRatePerHour;
        decimal? trubLoss = isSensorOrTap ? null : request.TrubLossLiters;
        decimal? mashDeadSpace = isSensorOrTap ? null : request.MashTunDeadSpaceLiters;
        decimal? packagingLoss = isSensorOrTap ? null : request.PackagingLossLiters;

        if (request.Type == EquipmentType.Boiler)
        {
            boilOffRate ??= targetSetup.DefaultBoilOffRatePerHour;
            trubLoss ??= targetSetup.DefaultKettleTrubLossLiters;
            mashDeadSpace ??= targetSetup.DefaultMashTunDeadSpaceLiters;
        }
        else if (request.Type == EquipmentType.Fermenter)
        {
            trubLoss ??= targetSetup.DefaultFermenterLossLiters;
        }
        else if (request.Type == EquipmentType.Keg || request.Type == EquipmentType.Other)
        {
            packagingLoss ??= targetSetup.DefaultPackagingLossLiters;
        }

        var isTap = request.Type == EquipmentType.Tap;
        var isBrewLinkSensor = request.Type == EquipmentType.Sensor && request.Subtype == EquipmentSubtype.BrewLink;
        var connectionType = isTap
            ? EquipmentConnectionType.None
            : (isBrewLinkSensor ? EquipmentConnectionType.BrewLink : (request.ConnectionType ?? EquipmentConnectionType.None));

        if (!isSetupOwner &&
            (connectionType != EquipmentConnectionType.None || !string.IsNullOrWhiteSpace(request.ConnectionConfigJson)))
        {
            return (EquipmentAccessResult.Forbidden, null, "Only brewery owners can configure equipment connectivity.");
        }

        string? plainConnectionToken = null;
        string? connectionTokenHash = null;
        if (connectionType == EquipmentConnectionType.HttpPush)
        {
            plainConnectionToken = GenerateConnectionToken();
            connectionTokenHash = HashConnectionToken(plainConnectionToken);
        }

        string? connectionConfigJson = request.ConnectionConfigJson;
        if (connectionType == EquipmentConnectionType.BrewLink)
        {
            if (request.Type != EquipmentType.Boiler && request.Type != EquipmentType.Fermenter && !isBrewLinkSensor)
            {
                return (EquipmentAccessResult.Conflict, null, "BrewLink connectivity is only supported on Boilers, Fermenters, and BrewLink sensors.");
            }

            if (string.IsNullOrWhiteSpace(connectionConfigJson))
            {
                if (isBrewLinkSensor)
                {
                    connectionConfigJson = null;
                }
                else
                {
                    return (EquipmentAccessResult.Conflict, null, "BrewLink configuration is required.");
                }
            }
            else
            {
                try
                {
                    var node = JsonNode.Parse(connectionConfigJson) as JsonObject;
                    var gwIdStr = node?["brewLinkGatewayId"]?.GetValue<string>();
                    var macStr = node?["targetMac"]?.GetValue<string>();
                    var nameStr = node?["targetName"]?.GetValue<string>();
                    int? slot = null;
                    if (node?["slot"] != null && int.TryParse(node["slot"]!.ToString(), out var parsedSlot))
                    {
                        slot = parsedSlot;
                    }

                    if (!Guid.TryParse(gwIdStr, out var parsedGwId) || (!isBrewLinkSensor && string.IsNullOrWhiteSpace(macStr) && !slot.HasValue && string.IsNullOrWhiteSpace(nameStr)))
                    {
                        return (EquipmentAccessResult.Conflict, null, "BrewLink configuration must include a valid brewLinkGatewayId and a target device (targetMac, slot, or targetName).");
                    }

                    var candidateGateway = await _db.BrewLinkGateways
                        .AsNoTracking()
                        .FirstOrDefaultAsync(g => g.Id == parsedGwId);

                    if (candidateGateway == null || !EquipmentAccessHelper.GatewayBelongsToSetupOwner(candidateGateway, targetSetup, userId))
                    {
                        return (EquipmentAccessResult.Conflict, null, "The specified BrewLink gateway was not found or is not paired.");
                    }

                    if (!string.IsNullOrWhiteSpace(macStr))
                    {
                        var normalizedMac = BrewLinkService.NormalizeMac(macStr);
                        node!["targetMac"] = normalizedMac;
                    }
                    connectionConfigJson = node!.ToJsonString();

                    if (isBrewLinkSensor && parsedGwId != Guid.Empty)
                    {
                        var existingSensor = await _db.Equipment
                            .FirstOrDefaultAsync(e => e.BrewerySetupId == targetSetupId && e.Subtype == EquipmentSubtype.BrewLink &&
                                e.ConnectionConfigJson != null && e.ConnectionConfigJson.Contains(parsedGwId.ToString()));
                        if (existingSensor != null)
                        {
                            existingSensor.Name = normalizedName;
                            existingSensor.BrewerySetupId = targetSetupId;
                            existingSensor.UpdatedAt = DateTime.UtcNow;
                            await _db.SaveChangesAsync();
                            return (EquipmentAccessResult.Success, ToDto(existingSensor, isSetupOwner), null);
                        }
                    }
                }
                catch (Exception ex) when (ex is not ArgumentException)
                {
                    return (EquipmentAccessResult.Conflict, null, "Invalid BrewLink configuration JSON.");
                }
                catch (ArgumentException ex)
                {
                    return (EquipmentAccessResult.Conflict, null, ex.Message);
                }
            }
        }

        var equipment = new Equipment
        {
            UserId = userId,
            BrewerySetupId = targetSetupId,
            Name = normalizedName,
            Type = request.Type,
            Subtype = subtype,
            Capacity = Math.Round(capacity, 2),
            Unit = inputUnit,
            CapacityLiters = Math.Round(capacityLiters, 2),
            CurrentVolume = Math.Round(currentVolume, 2),
            CurrentVolumeLiters = Math.Round(currentVolumeLiters, 2),
            BoilOffRatePerHour = boilOffRate,
            TrubLossLiters = trubLoss,
            MashTunDeadSpaceLiters = mashDeadSpace,
            PackagingLossLiters = packagingLoss,
            CurrentTemperatureC = (isTap || isBrewLinkSensor) ? null : request.CurrentTemperatureC,
            TemperatureUpdatedAt = (isTap || isBrewLinkSensor) ? null : (request.CurrentTemperatureC.HasValue ? DateTime.UtcNow : null),
            ConnectionType = connectionType,
            ConnectionToken = connectionTokenHash,
            ConnectionConfigJson = isTap ? null : ProtectConfigJson(connectionConfigJson),
            DisplayWidthPx = request.DisplayWidthPx,
            DisplayHeightPx = request.DisplayHeightPx,
            DisplayOrientation = request.DisplayOrientation ?? DisplayOrientation.Landscape,
            Description = request.Description?.Trim(),
            Notes = request.Notes?.Trim(),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Equipment.Add(equipment);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Duplicate equipment name constraint violated for user {UserId} in setup {SetupId}", userId, targetSetupId);
            return (EquipmentAccessResult.DuplicateName, null, "An equipment item with this name already exists in this brewery setup.");
        }

        _logger.LogInformation("Equipment {EquipmentId} created for user {UserId} in setup {SetupId}", equipment.Id, userId, targetSetupId);
        return (EquipmentAccessResult.Success, ToDto(equipment, isSetupOwner, plainConnectionToken), null);
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> UpdateEquipmentAsync(
        Guid id, UpdateEquipmentRequest request, string userId, bool force = false)
    {
        if (_db.Database.IsInMemory())
        {
            return await ExecuteUpdateEquipmentCoreAsync(id, request, userId, force);
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            try
            {
                var result = await ExecuteUpdateEquipmentCoreAsync(id, request, userId, force);
                if (result.Result == EquipmentAccessResult.Success)
                {
                    await tx.CommitAsync();
                }
                else
                {
                    await tx.RollbackAsync();
                }
                return result;
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                _logger.LogError(ex, "Failed to update equipment {EquipmentId}", id);
                throw;
            }
        });
    }

    private static bool IsVesselRoleIncompatible(EquipmentType newType, EquipmentSubtype newSubtype, BatchVesselSlot slot)
    {
        if (newType is EquipmentType.Sensor or EquipmentType.Tap ||
            newSubtype is EquipmentSubtype.ISpindel or EquipmentSubtype.Tilt or EquipmentSubtype.GenericSensor or EquipmentSubtype.BrewLink)
        {
            return true;
        }

        return slot switch
        {
            BatchVesselSlot.Hlt or BatchVesselSlot.MashTun or BatchVesselSlot.Boiler =>
                newType is not (EquipmentType.Boiler or EquipmentType.Other),
            BatchVesselSlot.Fermenter =>
                newType is not (EquipmentType.Fermenter or EquipmentType.Other),
            BatchVesselSlot.PackagingVessel =>
                newType is not (EquipmentType.Keg or EquipmentType.Other),
            _ => false
        };
    }

    private static bool IsEligibleTelemetrySensorRole(EquipmentType type, EquipmentSubtype subtype) =>
        type == EquipmentType.Sensor &&
        subtype is EquipmentSubtype.ISpindel or EquipmentSubtype.Tilt or EquipmentSubtype.GenericSensor;

    private async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> ExecuteUpdateEquipmentCoreAsync(
        Guid id, UpdateEquipmentRequest request, string userId, bool force)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .Include(e => e.AssignedBatch)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
            .FirstOrDefaultAsync(e => e.Id == id);

        if (equipment == null)
        {
            return (EquipmentAccessResult.NotFound, null, "Equipment not found.");
        }

        if (!EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Equipment not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(equipment, userId);
        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, null, "Viewers cannot edit equipment in this brewery setup.");
        }

        var setupChanged = request.BrewerySetupId.HasValue && request.BrewerySetupId.Value != equipment.BrewerySetupId;
        if (!isOwner)
        {
            if (setupChanged)
            {
                return (EquipmentAccessResult.Forbidden, null, "Only brewery owners can move equipment between setups.");
            }

            if ((request.ConnectionType.HasValue && request.ConnectionType.Value != equipment.ConnectionType) ||
                !string.IsNullOrWhiteSpace(request.ConnectionConfigJson) ||
                (request.Subtype == EquipmentSubtype.BrewLink && equipment.Subtype != EquipmentSubtype.BrewLink) ||
                (request.Type == EquipmentType.Tap && equipment.ConnectionType != EquipmentConnectionType.None))
            {
                return (EquipmentAccessResult.Forbidden, null, "Only brewery owners can configure equipment connectivity.");
            }
        }

        var preUpdateAuthorizedUserIds = EquipmentAccessHelper
            .GetAuthorizedSetupUserIds(equipment)
            .ToHashSet(StringComparer.Ordinal);
        var affectedTapIds = new HashSet<Guid>();
        var wasForceDecoupled = false;

        var targetSetupId = request.BrewerySetupId ?? equipment.BrewerySetupId;
        if (setupChanged)
        {
            var targetSetup = await _db.BrewerySetups
                .Include(s => s.Members)
                .FirstOrDefaultAsync(s => s.Id == request.BrewerySetupId!.Value &&
                    (s.UserId == userId || s.Members.Any(m => m.UserId == userId && m.Role == BreweryRole.Owner)));
            if (targetSetup == null)
            {
                return (EquipmentAccessResult.NotFound, null, "Brewery setup not found.");
            }

            equipment.BrewerySetupId = targetSetup.Id;
            equipment.BrewerySetup = targetSetup;
            isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);

            // Decouple tap/keg linkages when moving across setups
            if (equipment.Type == EquipmentType.Tap && equipment.AssignedKegId.HasValue)
            {
                equipment.AssignedKegId = null;
                equipment.AssignedKeg = null;
            }
            else if (equipment.Type == EquipmentType.Keg)
            {
                var attachedTaps = await _db.Equipment
                    .Where(e => e.AssignedKegId == id && e.BrewerySetupId != targetSetup.Id)
                    .ToListAsync();
                foreach (var tap in attachedTaps)
                {
                    tap.AssignedKegId = null;
                    tap.AssignedKeg = null;
                    affectedTapIds.Add(tap.Id);
                }
            }
        }

        var normalizedName = NormalizeEquipmentName(request.Name);
        var nameLower = normalizedName.ToLower();
        var isDuplicate = await _db.Equipment.AnyAsync(e =>
            e.BrewerySetupId == targetSetupId &&
            e.Id != id &&
            e.Name.ToLower() == nameLower);

        if (isDuplicate)
        {
            return (EquipmentAccessResult.DuplicateName, null, "An equipment item with this name already exists in this brewery setup.");
        }

        var userUnit = await GetUserPreferredUnitAsync(userId);
        var inputUnit = request.Unit ?? userUnit;
        var isSensorOrTap = request.Type is EquipmentType.Sensor or EquipmentType.Tap;
        var capacity = isSensorOrTap ? 0.0m : request.Capacity;
        var capacityLiters = isSensorOrTap ? 0.0m : ToLiters(capacity, inputUnit);
        var subtype = ResolveDefaultSubtype(request.Type, request.Subtype);
        var currentVolume = isSensorOrTap ? 0.0m : (request.CurrentVolume ?? equipment.CurrentVolume);
        var currentVolumeLiters = isSensorOrTap ? 0.0m : ToLiters(currentVolume, inputUnit);

        var previousType = equipment.Type;
        var previousSubtype = equipment.Subtype;
        var typeOrSubtypeChanged = request.Type != previousType || subtype != previousSubtype;

        // BE-H5 (Rule K): Guard active live batches when moving equipment across setups or changing Type/Subtype into an incompatible role
        if (setupChanged || typeOrSubtypeChanged)
        {
            var assignedBatchIds = equipment.AssignedBatchId.HasValue
                ? new HashSet<Guid> { equipment.AssignedBatchId.Value }
                : new HashSet<Guid>();
            var targetIds = new HashSet<Guid> { id };

            var activeBatches = await _db.Batches
                .Include(b => b.SensorAssignments)
                .Where(BatchLifecycle.UsesAnyEquipmentInActiveStage(targetIds, assignedBatchIds))
                .ToListAsync();

            var conflictingActiveBatches = new List<Batch>();
            foreach (var b in activeBatches)
            {
                if (setupChanged)
                {
                    conflictingActiveBatches.Add(b);
                    continue;
                }

                var vesselConflict =
                    (b.CurrentStage == BrewStage.Mash &&
                     ((b.HltId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Hlt)) ||
                      (b.MashTunId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.MashTun)) ||
                      (b.BoilerId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Boiler)))) ||
                    (b.CurrentStage == BrewStage.Boil &&
                     b.BoilerId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Boiler)) ||
                    (b.CurrentStage is BrewStage.Ferment or BrewStage.Condition &&
                     b.FermenterId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Fermenter)) ||
                    (b.CurrentStage == BrewStage.Package &&
                     b.PackagingVesselId == id && IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.PackagingVessel));

                var sensorConflict =
                    b.SensorAssignments.Any(sa =>
                        sa.EquipmentId == id &&
                        (sa.Stage == null ||
                         sa.Stage == b.CurrentStage ||
                         (b.CurrentStage == BrewStage.Condition &&
                          sa.Stage == BrewStage.Ferment &&
                          !b.SensorAssignments.Any(c => c.Stage == BrewStage.Condition)))) &&
                    !IsEligibleTelemetrySensorRole(request.Type, subtype);

                var assignedKegTapConflict =
                    assignedBatchIds.Contains(b.Id) && request.Type != previousType;

                if (vesselConflict || sensorConflict || assignedKegTapConflict)
                {
                    conflictingActiveBatches.Add(b);
                }
            }

            if (conflictingActiveBatches.Count > 0 && !force)
            {
                return (EquipmentAccessResult.ActiveBatchConflict, null,
                    "Equipment is currently in use by an active batch. Confirm force update to decouple it from active batches.");
            }

            var cleanupNow = DateTime.UtcNow;
            if (conflictingActiveBatches.Count > 0)
            {
                wasForceDecoupled = true;
                foreach (var b in conflictingActiveBatches)
                {
                    if (b.HltId == id) b.HltId = null;
                    if (b.MashTunId == id) b.MashTunId = null;
                    if (b.BoilerId == id) b.BoilerId = null;
                    if (b.FermenterId == id) b.FermenterId = null;
                    if (b.PackagingVesselId == id) b.PackagingVesselId = null;

                    var activeSensorsToRemove = b.SensorAssignments
                        .Where(sa => sa.EquipmentId == id)
                        .ToList();
                    if (activeSensorsToRemove.Count > 0)
                    {
                        _db.BatchSensorAssignments.RemoveRange(activeSensorsToRemove);
                        foreach (var sa in activeSensorsToRemove)
                        {
                            b.SensorAssignments.Remove(sa);
                        }
                    }

                    b.UpdatedAt = cleanupNow;
                }

                if (equipment.AssignedBatchId.HasValue && conflictingActiveBatches.Any(b => b.Id == equipment.AssignedBatchId.Value))
                {
                    equipment.AssignedBatchId = null;
                    equipment.AssignedBatch = null;
                    equipment.AssignedAt = null;
                }

                currentVolume = 0m;
                currentVolumeLiters = 0m;
                if (equipment.ConnectionType == EquipmentConnectionType.None && !request.CurrentTemperatureC.HasValue)
                {
                    equipment.CurrentSpecificGravity = null;
                    equipment.CurrentTemperatureC = null;
                    equipment.TemperatureUpdatedAt = null;
                }
            }

            // Reconcile past-stage / inactive batch references only when the new type/subtype makes the slot invalid (Rule K)
            if (typeOrSubtypeChanged)
            {
                var hltInvalid = IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Hlt);
                var mashTunInvalid = IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.MashTun);
                var boilerInvalid = IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Boiler);
                var fermenterInvalid = IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.Fermenter);
                var packagingInvalid = IsVesselRoleIncompatible(request.Type, subtype, BatchVesselSlot.PackagingVessel);

                if (hltInvalid || mashTunInvalid || boilerInvalid || fermenterInvalid || packagingInvalid)
                {
                    var referencingBatches = await _db.Batches
                        .Where(b => (hltInvalid && b.HltId == id) ||
                                    (mashTunInvalid && b.MashTunId == id) ||
                                    (boilerInvalid && b.BoilerId == id) ||
                                    (fermenterInvalid && b.FermenterId == id) ||
                                    (packagingInvalid && b.PackagingVesselId == id))
                        .ToListAsync();

                    foreach (var b in referencingBatches)
                    {
                        if (hltInvalid && b.HltId == id) b.HltId = null;
                        if (mashTunInvalid && b.MashTunId == id) b.MashTunId = null;
                        if (boilerInvalid && b.BoilerId == id) b.BoilerId = null;
                        if (fermenterInvalid && b.FermenterId == id) b.FermenterId = null;
                        if (packagingInvalid && b.PackagingVesselId == id) b.PackagingVesselId = null;
                        b.UpdatedAt = cleanupNow;
                    }
                }

                if (!IsEligibleTelemetrySensorRole(request.Type, subtype))
                {
                    var invalidSensorAssignments = await _db.BatchSensorAssignments
                        .Where(sa => sa.EquipmentId == id)
                        .ToListAsync();
                    if (invalidSensorAssignments.Count > 0)
                    {
                        _db.BatchSensorAssignments.RemoveRange(invalidSensorAssignments);
                    }
                }
            }
        }

        equipment.Name = normalizedName;
        equipment.Type = request.Type;
        equipment.Subtype = subtype;
        var isBrewLinkSensor = equipment.Type == EquipmentType.Sensor && equipment.Subtype == EquipmentSubtype.BrewLink;

        if (previousType == EquipmentType.Tap && request.Type != EquipmentType.Tap)
        {
            equipment.AssignedKegId = null;
            equipment.AssignedKeg = null;
            equipment.AssignedBatchId = null;
            equipment.AssignedBatch = null;
            equipment.AssignedAt = null;
        }
        else if (previousType == EquipmentType.Keg && request.Type != EquipmentType.Keg)
        {
            var attachedTaps = await _db.Equipment.Where(e => e.AssignedKegId == id).ToListAsync();
            foreach (var tap in attachedTaps)
            {
                tap.AssignedKegId = null;
                tap.AssignedKeg = null;
                affectedTapIds.Add(tap.Id);
            }
            equipment.AssignedBatchId = null;
            equipment.AssignedBatch = null;
            equipment.AssignedAt = null;
        }
        equipment.Capacity = Math.Round(capacity, 2);
        equipment.Unit = inputUnit;
        equipment.CapacityLiters = Math.Round(capacityLiters, 2);
        equipment.CurrentVolume = Math.Round(currentVolume, 2);
        equipment.CurrentVolumeLiters = Math.Round(currentVolumeLiters, 2);
        equipment.BoilOffRatePerHour = isSensorOrTap ? null : request.BoilOffRatePerHour;
        equipment.TrubLossLiters = isSensorOrTap ? null : request.TrubLossLiters;
        equipment.MashTunDeadSpaceLiters = isSensorOrTap ? null : request.MashTunDeadSpaceLiters;
        equipment.PackagingLossLiters = isSensorOrTap ? null : request.PackagingLossLiters;

        equipment.DisplayWidthPx = request.DisplayWidthPx;
        equipment.DisplayHeightPx = request.DisplayHeightPx;
        if (request.DisplayOrientation.HasValue)
        {
            equipment.DisplayOrientation = request.DisplayOrientation.Value;
        }

        string? newlyGeneratedPlainToken = null;
        if (equipment.Type == EquipmentType.Tap)
        {
            equipment.ConnectionType = EquipmentConnectionType.None;
            equipment.ConnectionToken = null;
            equipment.ConnectionConfigJson = null;
            equipment.CurrentTemperatureC = null;
            equipment.TemperatureUpdatedAt = null;
            equipment.CurrentSpecificGravity = null;
            equipment.CurrentPressureBar = null;
            equipment.CurrentBatteryPercent = null;
            equipment.CurrentBatteryVoltage = null;
            equipment.LastTelemetryAt = null;
            equipment.LatestMetricsJson = null;
        }
        else if (isOwner)
        {
            if (request.ConnectionType.HasValue)
            {
                equipment.ConnectionType = request.ConnectionType.Value;
            }

            isBrewLinkSensor = equipment.Type == EquipmentType.Sensor && equipment.Subtype == EquipmentSubtype.BrewLink;
            if (isBrewLinkSensor)
            {
                equipment.ConnectionType = EquipmentConnectionType.BrewLink;
            }

            if (equipment.ConnectionType == EquipmentConnectionType.HttpPush)
            {
                if (string.IsNullOrEmpty(equipment.ConnectionToken))
                {
                    newlyGeneratedPlainToken = GenerateConnectionToken();
                    equipment.ConnectionToken = HashConnectionToken(newlyGeneratedPlainToken);
                }
            }
            else
            {
                // Always clear HttpPush token when connection type changes away from HttpPush
                equipment.ConnectionToken = null;
            }

            if (equipment.ConnectionType == EquipmentConnectionType.BrewLink)
            {
                if (equipment.Type != EquipmentType.Boiler && equipment.Type != EquipmentType.Fermenter && !isBrewLinkSensor)
                {
                    return (EquipmentAccessResult.Conflict, null, "BrewLink connectivity is only supported on Boilers, Fermenters, and BrewLink sensors.");
                }

                var configToValidate = request.ConnectionConfigJson ?? equipment.ConnectionConfigJson;
                if (string.IsNullOrWhiteSpace(configToValidate))
                {
                    if (isBrewLinkSensor)
                    {
                        equipment.ConnectionConfigJson = null;
                    }
                    else
                    {
                        return (EquipmentAccessResult.Conflict, null, "BrewLink configuration is required.");
                    }
                }
                else
                {
                    try
                    {
                        var node = JsonNode.Parse(configToValidate) as JsonObject;
                        var gwIdStr = node?["brewLinkGatewayId"]?.GetValue<string>();
                        var macStr = node?["targetMac"]?.GetValue<string>();
                        var nameStr = node?["targetName"]?.GetValue<string>();
                        int? slot = null;
                        if (node?["slot"] != null && int.TryParse(node["slot"]!.ToString(), out var parsedSlot))
                        {
                            slot = parsedSlot;
                        }

                        if (!Guid.TryParse(gwIdStr, out var parsedGwId) || (!isBrewLinkSensor && string.IsNullOrWhiteSpace(macStr) && !slot.HasValue && string.IsNullOrWhiteSpace(nameStr)))
                        {
                            return (EquipmentAccessResult.Conflict, null, "BrewLink configuration must include a valid brewLinkGatewayId and a target device (targetMac, slot, or targetName).");
                        }

                        var candidateGateway = await _db.BrewLinkGateways
                            .AsNoTracking()
                            .FirstOrDefaultAsync(g => g.Id == parsedGwId);

                        var gatewayBelongsToTarget = candidateGateway != null &&
                            EquipmentAccessHelper.GatewayBelongsToSetupOwner(candidateGateway, equipment.BrewerySetup, equipment.UserId);

                        if (!gatewayBelongsToTarget)
                        {
                            // If equipment was moved to a setup with a different owner and caller didn't specify a new gateway config, clear the binding
                            if (setupChanged && request.ConnectionConfigJson == null && !isBrewLinkSensor)
                            {
                                equipment.ConnectionType = EquipmentConnectionType.None;
                                equipment.ConnectionConfigJson = null;
                            }
                            else
                            {
                                return (EquipmentAccessResult.Conflict, null, "The specified BrewLink gateway was not found or is not paired.");
                            }
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(macStr))
                            {
                                var normalizedMac = BrewLinkService.NormalizeMac(macStr);
                                node!["targetMac"] = normalizedMac;
                            }
                            equipment.ConnectionConfigJson = node!.ToJsonString();
                        }
                    }
                    catch (Exception ex) when (ex is not ArgumentException)
                    {
                        return (EquipmentAccessResult.Conflict, null, "Invalid BrewLink configuration JSON.");
                    }
                    catch (ArgumentException ex)
                    {
                        return (EquipmentAccessResult.Conflict, null, ex.Message);
                    }
                }
            }
            else if (request.ConnectionConfigJson != null)
            {
                equipment.ConnectionConfigJson = ProtectConfigJson(request.ConnectionConfigJson, equipment.ConnectionConfigJson);
            }
            else if (equipment.ConnectionType == EquipmentConnectionType.None)
            {
                equipment.ConnectionConfigJson = null;
            }

            if (isBrewLinkSensor)
            {
                equipment.CurrentTemperatureC = null;
                equipment.TemperatureUpdatedAt = null;
                equipment.CurrentSpecificGravity = null;
                equipment.CurrentPressureBar = null;
                equipment.CurrentBatteryPercent = null;
                equipment.CurrentBatteryVoltage = null;
                equipment.LatestMetricsJson = null;
                equipment.LastTelemetryAt = null;
            }
            else if (request.CurrentTemperatureC.HasValue)
            {
                equipment.CurrentTemperatureC = request.CurrentTemperatureC.Value;
                equipment.TemperatureUpdatedAt = DateTime.UtcNow;
            }
        }
        else
        {
            if (request.CurrentTemperatureC.HasValue && !isBrewLinkSensor)
            {
                equipment.CurrentTemperatureC = request.CurrentTemperatureC.Value;
                equipment.TemperatureUpdatedAt = DateTime.UtcNow;
            }
        }

        equipment.Description = request.Description?.Trim();
        equipment.Notes = request.Notes?.Trim();
        equipment.UpdatedAt = DateTime.UtcNow;

        if (isBrewLinkSensor && !string.IsNullOrWhiteSpace(equipment.ConnectionConfigJson))
        {
            try
            {
                var node = JsonNode.Parse(equipment.ConnectionConfigJson) as JsonObject;
                var gwIdStr = node?["brewLinkGatewayId"]?.GetValue<string>();
                if (Guid.TryParse(gwIdStr, out var parsedGwId))
                {
                    var setupOwnerId = equipment.BrewerySetup?.UserId ?? equipment.UserId;
                    var linkedGateway = await _db.BrewLinkGateways
                        .FirstOrDefaultAsync(g => g.Id == parsedGwId && (g.UserId == userId || g.UserId == setupOwnerId));
                    if (linkedGateway != null && linkedGateway.Name != equipment.Name)
                    {
                        linkedGateway.Name = equipment.Name;
                        linkedGateway.UpdatedAt = DateTime.UtcNow;
                    }
                }
            }
            catch
            {
                // Best-effort name sync
            }
        }

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Duplicate equipment name constraint violated when updating equipment {EquipmentId}", equipment.Id);
            return (EquipmentAccessResult.DuplicateName, null, "An equipment item with this name already exists in this brewery setup.");
        }

        if (wasForceDecoupled && _broadcastService != null)
        {
            await BroadcastForceDecoupledEquipmentAsync(
                equipment,
                previousType,
                preUpdateAuthorizedUserIds,
                affectedTapIds);
        }

        _logger.LogInformation("Equipment {EquipmentId} updated by user {UserId}", equipment.Id, userId);
        return (EquipmentAccessResult.Success, ToDto(equipment, isOwner, newlyGeneratedPlainToken), null);
    }

    private async Task BroadcastForceDecoupledEquipmentAsync(
        Equipment equipment,
        EquipmentType previousType,
        HashSet<string> preUpdateAuthorizedUserIds,
        HashSet<Guid> affectedTapIds)
    {
        if (_broadcastService == null)
        {
            return;
        }

        var timestamp = equipment.UpdatedAt;
        var fillPercentage = equipment.CapacityLiters > 0m
            ? Math.Round(Math.Clamp((equipment.CurrentVolumeLiters / equipment.CapacityLiters) * 100m, 0m, 100m), 1)
            : 0m;

        var recipients = new HashSet<string>(preUpdateAuthorizedUserIds, StringComparer.Ordinal);
        foreach (var uid in EquipmentAccessHelper.GetAuthorizedSetupUserIds(equipment))
        {
            recipients.Add(uid);
        }

        var update = new EquipmentTelemetryUpdateDto(
            EquipmentId: equipment.Id,
            EquipmentName: equipment.Name,
            TemperatureC: equipment.CurrentTemperatureC,
            Timestamp: timestamp,
            Source: "BatchVesselUpdate",
            BatchId: null,
            SpecificGravity: equipment.CurrentSpecificGravity,
            CurrentVolumeLiters: equipment.CurrentVolumeLiters,
            FillPercentage: fillPercentage,
            PressureBar: equipment.CurrentPressureBar,
            BatteryPercent: equipment.CurrentBatteryPercent,
            BatteryVoltage: equipment.CurrentBatteryVoltage,
            TiltDegrees: null,
            Rssi: null,
            MetricsJson: equipment.LatestMetricsJson,
            Connected: null
        );

        foreach (var uid in recipients)
        {
            _broadcastService.BroadcastEquipmentReading(uid, update);
        }

        if (previousType == EquipmentType.Keg)
        {
            var tapsToNotify = await _db.Equipment
                .AsNoTracking()
                .Include(e => e.BrewerySetup)
                    .ThenInclude(s => s!.Members)
                .Where(e => e.Type == EquipmentType.Tap &&
                            (e.AssignedKegId == equipment.Id || affectedTapIds.Contains(e.Id)))
                .ToListAsync();

            foreach (var tap in tapsToNotify)
            {
                var tapUpdate = new EquipmentTelemetryUpdateDto(
                    EquipmentId: tap.Id,
                    EquipmentName: tap.Name,
                    TemperatureC: equipment.CurrentTemperatureC,
                    Timestamp: timestamp,
                    Source: "BatchVesselUpdate",
                    BatchId: tap.AssignedBatchId,
                    SpecificGravity: null,
                    CurrentVolumeLiters: 0m,
                    FillPercentage: fillPercentage,
                    PressureBar: null,
                    BatteryPercent: null,
                    BatteryVoltage: null,
                    TiltDegrees: null,
                    Rssi: null,
                    MetricsJson: null,
                    Connected: null
                );

                foreach (var uid in EquipmentAccessHelper.GetAuthorizedSetupUserIds(tap))
                {
                    _broadcastService.BroadcastEquipmentReading(uid, tapUpdate);
                }
            }
        }
    }

    public async Task<EquipmentAccessResult> DeleteEquipmentAsync(Guid id, string userId, bool force = false)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == id);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return EquipmentAccessResult.NotFound;
        }

        if (!EquipmentAccessHelper.CanDelete(equipment, userId))
        {
            return EquipmentAccessResult.Forbidden;
        }

        List<Equipment> itemsToDelete;
        BrewLinkGateway? gatewayToDelete = null;

        if (equipment.Subtype == EquipmentSubtype.BrewLink &&
            BrewLinkLifecycleHelper.TryParseBrewLinkConfig(equipment.ConnectionConfigJson, out var parsedGwId, out _, out _) &&
            parsedGwId.HasValue)
        {
            var ownedGateway = await _db.BrewLinkGateways
                .FirstOrDefaultAsync(g => g.Id == parsedGwId.Value && g.UserId == userId);

            if (ownedGateway != null)
            {
                itemsToDelete = await BrewLinkLifecycleHelper.FindBrewLinkGatewayGroupAsync(_db, parsedGwId.Value, ownedGateway.UserId, equipment);
                gatewayToDelete = ownedGateway;
            }
            else
            {
                // Non-gateway-owner deleting a BrewLink sensor deletes only the primary item
                itemsToDelete = [equipment];
            }
        }
        else
        {
            itemsToDelete = [equipment];
        }

        // Active batch guard: Check if equipment (or attached BrewLink devices) is assigned to active batches unless force flag is set
        if (!force)
        {
            var hasActiveBatches = await BrewLinkLifecycleHelper.HasActiveBatchesForEquipmentGroupAsync(_db, itemsToDelete);
            if (hasActiveBatches)
            {
                _logger.LogWarning("Rejecting deletion of equipment {EquipmentId} as it (or attached BrewLink equipment) is in use by active batches and force flag was false", id);
                return EquipmentAccessResult.Conflict;
            }
        }

        if (gatewayToDelete != null && _brewLinkService != null)
        {
            await _brewLinkService.RevokeGatewayTokenBestEffortAsync(gatewayToDelete);
        }

        await BrewLinkLifecycleHelper.CleanEquipmentGroupRelationsAndRemoveAsync(_db, itemsToDelete, gatewayToDelete);

        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Database conflict occurred while deleting equipment {EquipmentId}", id);
            return EquipmentAccessResult.Conflict;
        }

        _logger.LogInformation("Equipment {EquipmentId} deleted by user {UserId} (total items removed: {Count})", id, userId, itemsToDelete.Count);
        return EquipmentAccessResult.Success;
    }

    public async Task<(EquipmentAccessResult Result, List<EquipmentActiveBatchDto>? Batches)> GetActiveBatchesForEquipmentAsync(
        Guid equipmentId, string userId)
    {
        var equipment = await _db.Equipment.AsNoTracking()
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == equipmentId &&
                ((e.BrewerySetup != null && (e.BrewerySetup.UserId == userId || e.BrewerySetup.Members.Any(m => m.UserId == userId))) ||
                 (e.BrewerySetup == null && e.UserId == userId)));

        if (equipment == null)
        {
            return (EquipmentAccessResult.NotFound, null);
        }

        List<Equipment> targetGroup;
        if (equipment.Subtype == EquipmentSubtype.BrewLink &&
            BrewLinkLifecycleHelper.TryParseBrewLinkConfig(equipment.ConnectionConfigJson, out var parsedGwId, out _, out _) &&
            parsedGwId.HasValue)
        {
            var ownedGateway = await _db.BrewLinkGateways.AsNoTracking()
                .FirstOrDefaultAsync(g => g.Id == parsedGwId.Value && g.UserId == userId);

            targetGroup = ownedGateway != null
                ? await BrewLinkLifecycleHelper.FindBrewLinkGatewayGroupAsync(_db, parsedGwId.Value, ownedGateway.UserId, equipment)
                : [equipment];
        }
        else
        {
            targetGroup = [equipment];
        }

        var targetIds = targetGroup.Select(e => e.Id).ToHashSet();
        var assignedBatchIds = targetGroup
            .Where(e => e.AssignedBatchId.HasValue)
            .Select(e => e.AssignedBatchId!.Value)
            .ToHashSet();

        var batchList = await _db.Batches.AsNoTracking()
            .Where(BatchLifecycle.UsesAnyEquipmentInActiveStage(targetIds, assignedBatchIds))
            .OrderByDescending(b => b.BrewDate)
            .ThenByDescending(b => b.CreatedAt)
            .Select(b => new
            {
                b.Id,
                b.BatchCode,
                b.Name,
                b.Status,
                b.CurrentStage,
                IsBoiler = (b.CurrentStage == BrewStage.Mash || b.CurrentStage == BrewStage.Boil) && b.BoilerId.HasValue && targetIds.Contains(b.BoilerId.Value),
                IsFermenter = (b.CurrentStage == BrewStage.Ferment || b.CurrentStage == BrewStage.Condition) && b.FermenterId.HasValue && targetIds.Contains(b.FermenterId.Value),
                IsHlt = b.CurrentStage == BrewStage.Mash && b.HltId.HasValue && targetIds.Contains(b.HltId.Value),
                IsMashTun = b.CurrentStage == BrewStage.Mash && b.MashTunId.HasValue && targetIds.Contains(b.MashTunId.Value),
                IsPackaging = b.CurrentStage == BrewStage.Package && b.PackagingVesselId.HasValue && targetIds.Contains(b.PackagingVesselId.Value),
                IsSensor = b.SensorAssignments.Any(sa =>
                    targetIds.Contains(sa.EquipmentId) &&
                    (sa.Stage == null ||
                     sa.Stage == b.CurrentStage ||
                     (b.CurrentStage == BrewStage.Condition &&
                      sa.Stage == BrewStage.Ferment &&
                      !b.SensorAssignments.Any(c => c.Stage == BrewStage.Condition)))),
                IsAssigned = assignedBatchIds.Contains(b.Id)
            })
            .ToListAsync();

        var activeBatches = batchList.Select(b =>
        {
            string? role = b.IsBoiler ? "Boiler" :
                           b.IsFermenter ? "Fermenter" :
                           b.IsHlt ? "Hlt" :
                           b.IsMashTun ? "MashTun" :
                           b.IsPackaging ? "Packaging" :
                           b.IsSensor ? "Sensor" :
                           b.IsAssigned ? (equipment.Type == EquipmentType.Tap ? "Tap" : "Keg") : null;

            return new EquipmentActiveBatchDto(
                b.Id,
                b.BatchCode,
                b.Name,
                b.Status,
                b.CurrentStage,
                role
            );
        }).ToList();

        return (EquipmentAccessResult.Success, activeBatches);
    }

    public static EquipmentSubtype ResolveDefaultSubtype(EquipmentType type, EquipmentSubtype? requested)
    {
        if (requested.HasValue)
        {
            return requested.Value;
        }

        return type switch
        {
            EquipmentType.Boiler => EquipmentSubtype.AllInOne,
            EquipmentType.Fermenter => EquipmentSubtype.Bucket,
            EquipmentType.Keg => EquipmentSubtype.Cornelius,
            EquipmentType.Sensor => EquipmentSubtype.GenericSensor,
            EquipmentType.Tap => EquipmentSubtype.StandardTap,
            _ => EquipmentSubtype.Other
        };
    }

    private async Task<VolumeUnit> GetUserPreferredUnitAsync(string userId)
    {
        var unit = await _db.Users
            .Where(u => u.Id == userId)
            .Select(u => (VolumeUnit?)u.PreferredVolumeUnit)
            .FirstOrDefaultAsync();

        return unit ?? VolumeUnit.Liters;
    }

    private static decimal ToLiters(decimal capacity, VolumeUnit unit) => unit switch
    {
        VolumeUnit.Gallons => capacity * GallonsToLitersFactor,
        _ => capacity
    };

    private string? ResolveBatchLabelUrl(Batch? batch)
    {
        if (batch == null || _urlSigner == null) return null;
        if (batch.RecipeId.HasValue)
        {
            var recipeLabel = _db.RecipeLabels.AsNoTracking().FirstOrDefault(l => l.RecipeId == batch.RecipeId.Value);
            if (recipeLabel != null)
            {
                return _urlSigner.BuildSignedImageUrl("", batch.RecipeId.Value, "card", 640, recipeLabel.Version);
            }
        }
        return _urlSigner.BuildDefaultImageUrl("", "card", 640, DefaultLabelGenerator.CurrentSha256);
    }

    private EquipmentDto ToDto(Equipment e, bool isOwner = true, string? plaintextConnectionToken = null)
    {
        var assignedKeg = e.AssignedKeg;
        if (assignedKeg == null && e.AssignedKegId.HasValue)
        {
            assignedKeg = _db.Equipment
                .Include(k => k.AssignedBatch)
                .FirstOrDefault(k => k.Id == e.AssignedKegId.Value);
        }

        var assignedBatch = e.AssignedBatch;
        if (assignedBatch == null && e.AssignedBatchId.HasValue)
        {
            assignedBatch = _db.Batches.FirstOrDefault(b => b.Id == e.AssignedBatchId.Value);
        }

        AssignedKegSummaryDto? assignedKegSummary = null;
        if (assignedKeg != null)
        {
            var kegFill = assignedKeg.CapacityLiters > 0
                ? Math.Round(Math.Clamp((assignedKeg.CurrentVolumeLiters / assignedKeg.CapacityLiters) * 100m, 0m, 100m), 1)
                : 0m;
            var kegBatch = assignedKeg.AssignedBatch;
            assignedKegSummary = new AssignedKegSummaryDto(
                assignedKeg.Id,
                assignedKeg.Name,
                assignedKeg.Subtype,
                assignedKeg.CapacityLiters,
                assignedKeg.CurrentVolumeLiters,
                assignedKeg.Unit,
                kegFill,
                kegBatch != null
                    ? new TapAssignedBatchDto(
                        kegBatch.Id,
                        kegBatch.BatchCode,
                        kegBatch.Name,
                        kegBatch.BeerStyle,
                        kegBatch.AlcoholByVolume,
                        assignedKeg.AssignedAt,
                        kegBatch.RecipeId,
                        ResolveBatchLabelUrl(kegBatch))
                    : null,
                assignedKeg.CurrentTemperatureC,
                assignedKeg.TemperatureUpdatedAt
            );
        }

        var effectiveBatch = assignedKeg?.AssignedBatch ?? assignedBatch;
        var effectiveAssignedAt = assignedKeg?.AssignedAt ?? e.AssignedAt;
        var batchLabelUrl = effectiveBatch != null ? ResolveBatchLabelUrl(effectiveBatch) : null;

        return BuildDto(e, isOwner, effectiveBatch, effectiveAssignedAt, assignedKegSummary, assignedKeg, batchLabelUrl, plaintextConnectionToken);
    }

    internal static EquipmentDto ToBasicEquipmentDto(Equipment e, bool isOwner = true) =>
        BuildDto(e, isOwner, effectiveBatch: null, effectiveAssignedAt: null, assignedKegSummary: null, assignedKeg: null, effectiveBatchLabelUrl: null);

    private static EquipmentDto BuildDto(
        Equipment e,
        bool isOwner,
        Batch? effectiveBatch,
        DateTime? effectiveAssignedAt,
        AssignedKegSummaryDto? assignedKegSummary,
        Equipment? assignedKeg,
        string? effectiveBatchLabelUrl,
        string? plaintextConnectionToken = null)
    {
        var fillPercentage = e.CapacityLiters > 0
            ? Math.Round(Math.Clamp((e.CurrentVolumeLiters / e.CapacityLiters) * 100m, 0m, 100m), 1)
            : 0m;

        decimal? fillLevelPercent = e.Type switch
        {
            EquipmentType.Keg => fillPercentage,
            EquipmentType.Tap => assignedKegSummary != null ? assignedKegSummary.FillPercentage : null,
            _ => fillPercentage
        };

        var isBrewLinkSensor = e.Type == EquipmentType.Sensor && e.Subtype == EquipmentSubtype.BrewLink;

        var effectiveFillPercentage = e.Type == EquipmentType.Tap
            ? (assignedKegSummary?.FillPercentage ?? 0m)
            : fillPercentage;

        var effectiveTemperatureC = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? (e.Type == EquipmentType.Tap ? assignedKeg?.CurrentTemperatureC : null)
            : e.CurrentTemperatureC;

        var effectiveTemperatureUpdatedAt = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? (e.Type == EquipmentType.Tap ? assignedKeg?.TemperatureUpdatedAt : null)
            : e.TemperatureUpdatedAt;

        var effectiveConnectionType = e.Type == EquipmentType.Tap
            ? EquipmentConnectionType.None
            : e.ConnectionType;

        var effectiveConnectionToken = e.Type == EquipmentType.Tap || !isOwner
            ? null
            : plaintextConnectionToken;

        var hasConnectionToken = e.Type != EquipmentType.Tap &&
            isOwner &&
            e.ConnectionType == EquipmentConnectionType.HttpPush &&
            !string.IsNullOrEmpty(e.ConnectionToken);

        var effectiveConnectionConfigJson = e.Type == EquipmentType.Tap || !isOwner
            ? null
            : SanitizeConfigJson(e.ConnectionConfigJson);

        var effectiveSpecificGravity = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? null
            : e.CurrentSpecificGravity;

        var effectivePressureBar = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? null
            : e.CurrentPressureBar;

        var effectiveBatteryPercent = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? null
            : e.CurrentBatteryPercent;

        var effectiveBatteryVoltage = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? null
            : e.CurrentBatteryVoltage;

        var effectiveLastTelemetryAt = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? (e.Type == EquipmentType.Tap ? assignedKeg?.LastTelemetryAt : null)
            : e.LastTelemetryAt;

        var effectiveLatestMetricsJson = (e.Type == EquipmentType.Tap || isBrewLinkSensor)
            ? null
            : e.LatestMetricsJson;

        return new EquipmentDto(
            e.Id,
            e.BrewerySetupId,
            e.Name,
            e.Type,
            e.Subtype,
            e.Capacity,
            e.Unit,
            e.CapacityLiters,
            e.CurrentVolume,
            e.CurrentVolumeLiters,
            e.BoilOffRatePerHour,
            e.TrubLossLiters,
            e.MashTunDeadSpaceLiters,
            e.PackagingLossLiters,
            effectiveFillPercentage,
            effectiveTemperatureC,
            effectiveTemperatureUpdatedAt,
            effectiveConnectionType,
            effectiveConnectionToken,
            effectiveConnectionConfigJson,
            e.Description,
            e.Notes,
            e.CreatedAt,
            e.UpdatedAt,
            effectiveSpecificGravity,
            effectivePressureBar,
            effectiveBatteryPercent,
            effectiveBatteryVoltage,
            effectiveLastTelemetryAt,
            effectiveLatestMetricsJson,
            e.DisplayWidthPx,
            e.DisplayHeightPx,
            e.DisplayOrientation,
            e.DisplayLinkEnabled,
            effectiveBatch != null
                ? new TapAssignedBatchDto(
                    effectiveBatch.Id,
                    effectiveBatch.BatchCode,
                    effectiveBatch.Name,
                    effectiveBatch.BeerStyle,
                    effectiveBatch.AlcoholByVolume,
                    effectiveAssignedAt,
                    effectiveBatch.RecipeId,
                    effectiveBatchLabelUrl)
                : null,
            e.AssignedKegId,
            assignedKegSummary,
            e.AssignedBatchId,
            fillLevelPercent,
            hasConnectionToken
        );
    }

    private static string? SanitizeConfigJson(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return configJson;

        try
        {
            var node = JsonNode.Parse(configJson);
            if (node is JsonObject obj && obj.ContainsKey("password"))
            {
                if (obj["password"] != null)
                {
                    obj["hasPassword"] = true;
                }
                obj.Remove("password");
                return obj.ToJsonString();
            }
            return configJson;
        }
        catch
        {
            return configJson;
        }
    }

    private string? ProtectConfigJson(string? configJson, string? existingConfigJson = null)
    {
        if (string.IsNullOrWhiteSpace(configJson) || _protector == null) return configJson;

        try
        {
            var node = JsonNode.Parse(configJson);
            if (node is JsonObject obj && obj.ContainsKey("password"))
            {
                var rawPassword = obj["password"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(rawPassword))
                {
                    obj["password"] = _protector.Protect(rawPassword);
                }
                else
                {
                    var preserved = false;
                    if (existingConfigJson != null)
                    {
                        try
                        {
                            var existingNode = JsonNode.Parse(existingConfigJson);
                            if (existingNode is JsonObject existingObj &&
                                existingObj.ContainsKey("password") &&
                                existingObj["password"] != null &&
                                ConfigTargetMatches(obj, existingObj))
                            {
                                obj["password"] = existingObj["password"]!.DeepClone();
                                preserved = true;
                            }
                        }
                        catch
                        {
                            // ignore parse error
                        }
                    }

                    if (!preserved)
                    {
                        obj.Remove("password");
                    }
                }
                return obj.ToJsonString();
            }
            return configJson;
        }
        catch
        {
            return configJson;
        }
    }

    private static bool ConfigTargetMatches(JsonObject current, JsonObject existing)
    {
        var currentHost = (current["brokerHost"] ?? current["BrokerHost"])?.ToString()?.Trim();
        var existingHost = (existing["brokerHost"] ?? existing["BrokerHost"])?.ToString()?.Trim();
        var currentPort = (current["brokerPort"] ?? current["BrokerPort"])?.ToString()?.Trim();
        var existingPort = (existing["brokerPort"] ?? existing["BrokerPort"])?.ToString()?.Trim();
        var currentUrl = (current["url"] ?? current["Url"])?.ToString()?.Trim();
        var existingUrl = (existing["url"] ?? existing["Url"])?.ToString()?.Trim();

        return string.Equals(currentHost, existingHost, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(currentPort, existingPort, StringComparison.Ordinal) &&
               string.Equals(currentUrl, existingUrl, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? NewToken)> RegenerateConnectionTokenAsync(
        Guid id, string userId)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup)
                .ThenInclude(s => s!.Members)
            .Include(e => e.AssignedBatch)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
            .FirstOrDefaultAsync(e => e.Id == id);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, null, null);
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        if (!isOwner)
        {
            return (EquipmentAccessResult.Forbidden, null, null);
        }

        if (equipment.Type == EquipmentType.Tap)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, null);
        }

        var newToken = GenerateConnectionToken();
        equipment.ConnectionToken = HashConnectionToken(newToken);
        equipment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        _logger.LogInformation("Connection token regenerated for equipment {EquipmentId} by user {UserId}", id, userId);

        return (EquipmentAccessResult.Success, ToDto(equipment, isOwner: true, plaintextConnectionToken: newToken), newToken);
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> AssignTapAsync(
        Guid tapId, AssignTapRequest request, string userId)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup).ThenInclude(s => s!.Members)
            .Include(e => e.AssignedBatch)
            .Include(e => e.AssignedKeg).ThenInclude(k => k!.AssignedBatch)
            .FirstOrDefaultAsync(e => e.Id == tapId);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Equipment not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(equipment, userId);

        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, null, "You do not have permission to manage this tap.");
        }

        if (equipment.Type != EquipmentType.Tap)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Only tap equipment can be assigned a batch or keg.");
        }

        // Unassignment case
        if (!request.BatchId.HasValue && !request.KegId.HasValue)
        {
            equipment.AssignedKegId = null;
            equipment.AssignedKeg = null;
            equipment.AssignedBatchId = null;
            equipment.AssignedBatch = null;
            equipment.AssignedAt = null;
            equipment.UpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            _logger.LogInformation("Unassigned tap {TapId} by user {UserId}", tapId, userId);
            return (EquipmentAccessResult.Success, ToDto(equipment, isOwner), null);
        }

        // Assign Keg case
        if (request.KegId.HasValue)
        {
            var keg = await _db.Equipment
                .Include(k => k.AssignedBatch)
                .Include(k => k.BrewerySetup).ThenInclude(s => s!.Members)
                .FirstOrDefaultAsync(k => k.Id == request.KegId.Value);

            if (keg == null || !EquipmentAccessHelper.IsMember(keg, userId))
            {
                return (EquipmentAccessResult.NotFound, null, "Keg not found.");
            }

            if (keg.BrewerySetupId != equipment.BrewerySetupId)
            {
                return (EquipmentAccessResult.Forbidden, null, "Keg does not belong to the same brewery setup as the tap.");
            }

            if (keg.Type != EquipmentType.Keg)
            {
                return (EquipmentAccessResult.InvalidTapAssignment, null, "Selected equipment is not a keg.");
            }

            equipment.AssignedKegId = keg.Id;
            equipment.AssignedKeg = keg;
            equipment.AssignedBatchId = null;
            equipment.AssignedBatch = null;
            equipment.AssignedAt = DateTime.UtcNow;
            equipment.UpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            _logger.LogInformation("Assigned keg {KegId} ({KegName}) to tap {TapId} by user {UserId}", keg.Id, keg.Name, tapId, userId);
            return (EquipmentAccessResult.Success, ToDto(equipment, isOwner), null);
        }

        // Direct Batch case
        var batch = await _db.Batches
            .Include(b => b.BrewerySetup).ThenInclude(s => s!.Members)
            .Include(b => b.Recipe).ThenInclude(r => r!.Label)
            .FirstOrDefaultAsync(b => b.Id == request.BatchId!.Value);

        if (batch == null || (batch.BrewerySetup != null && !(batch.BrewerySetup.UserId == userId || batch.BrewerySetup.Members.Any(m => m.UserId == userId))) || (batch.BrewerySetup == null && batch.UserId != userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Batch not found.");
        }

        if (batch.BrewerySetupId != equipment.BrewerySetupId)
        {
            return (EquipmentAccessResult.Forbidden, null, "Batch does not belong to the same brewery setup as the tap.");
        }

        if (batch.Status == BatchStatus.Archived)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Archived batches cannot be assigned to a tap.");
        }

        var isServable = batch.CurrentStage is BrewStage.Condition or BrewStage.Package ||
                         batch.Status is BatchStatus.Conditioning or BatchStatus.Completed;

        if (!isServable)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Batch is not servable yet. Taps can only be assigned batches in conditioning or packaging stages.");
        }

        equipment.AssignedBatchId = batch.Id;
        equipment.AssignedBatch = batch;
        equipment.AssignedKegId = null;
        equipment.AssignedKeg = null;
        equipment.AssignedAt = DateTime.UtcNow;
        equipment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        _logger.LogInformation("Assigned direct batch {BatchId} ({BatchCode}) to tap {TapId} by user {UserId}", batch.Id, batch.BatchCode, tapId, userId);
        return (EquipmentAccessResult.Success, ToDto(equipment, isOwner), null);
    }

    public async Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> AssignKegBatchAsync(
        Guid kegId, AssignKegBatchRequest request, string userId)
    {
        var keg = await _db.Equipment
            .Include(e => e.BrewerySetup).ThenInclude(s => s!.Members)
            .Include(e => e.AssignedBatch)
            .FirstOrDefaultAsync(e => e.Id == kegId);

        if (keg == null || !EquipmentAccessHelper.IsMember(keg, userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Keg not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(keg, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(keg, userId);

        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, null, "You do not have permission to manage this keg.");
        }

        if (keg.Type != EquipmentType.Keg)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Selected equipment is not a keg.");
        }

        // Kick / Clear keg
        if (!request.BatchId.HasValue)
        {
            keg.AssignedBatchId = null;
            keg.AssignedBatch = null;
            keg.AssignedAt = null;
            keg.CurrentVolume = 0m;
            keg.CurrentVolumeLiters = 0m;
            keg.UpdatedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            _logger.LogInformation("Kicked keg {KegId} by user {UserId}", kegId, userId);
            return (EquipmentAccessResult.Success, ToDto(keg, isOwner), null);
        }

        // Fill keg with batch
        var batch = await _db.Batches
            .Include(b => b.BrewerySetup).ThenInclude(s => s!.Members)
            .Include(b => b.Recipe).ThenInclude(r => r!.Label)
            .FirstOrDefaultAsync(b => b.Id == request.BatchId.Value);

        if (batch == null || (batch.BrewerySetup != null && !(batch.BrewerySetup.UserId == userId || batch.BrewerySetup.Members.Any(m => m.UserId == userId))) || (batch.BrewerySetup == null && batch.UserId != userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Batch not found.");
        }

        if (batch.BrewerySetupId != keg.BrewerySetupId)
        {
            return (EquipmentAccessResult.Forbidden, null, "Batch does not belong to the same brewery setup as the keg.");
        }

        if (batch.Status == BatchStatus.Archived)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Archived batches cannot be filled into a keg.");
        }

        var isServable = batch.CurrentStage is BrewStage.Condition or BrewStage.Package ||
                         batch.Status is BatchStatus.Conditioning or BatchStatus.Completed;

        if (!isServable)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Batch is not servable yet. Kegs can only be filled with batches in conditioning or packaging stages.");
        }

        keg.AssignedBatchId = batch.Id;
        keg.AssignedBatch = batch;
        keg.AssignedAt = DateTime.UtcNow;

        if (request.VolumeLiters.HasValue)
        {
            var vol = Math.Max(0m, request.VolumeLiters.Value);
            keg.CurrentVolumeLiters = vol;
            keg.CurrentVolume = keg.Unit == VolumeUnit.Gallons ? Math.Round(vol / GallonsToLitersFactor, 2) : vol;
        }
        else
        {
            // Default to full capacity
            keg.CurrentVolumeLiters = keg.CapacityLiters;
            keg.CurrentVolume = keg.Capacity;
        }

        keg.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        _logger.LogInformation("Filled keg {KegId} ({KegName}) with batch {BatchId} ({Volume}L) by user {UserId}", kegId, keg.Name, batch.Id, keg.CurrentVolumeLiters, userId);
        return (EquipmentAccessResult.Success, ToDto(keg, isOwner), null);
    }

    public Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> AssignTapBatchAsync(
        Guid tapId, Guid batchId, string userId)
    {
        return AssignTapAsync(tapId, new AssignTapRequest(BatchId: batchId), userId);
    }

    public Task<(EquipmentAccessResult Result, EquipmentDto? Equipment, string? ErrorMessage)> UnassignTapBatchAsync(
        Guid tapId, string userId)
    {
        return AssignTapAsync(tapId, new AssignTapRequest(), userId);
    }

    public async Task<(EquipmentAccessResult Result, TapDisplayLinkDto? Link, string? ErrorMessage)> GetTapDisplayLinkAsync(
        Guid tapId, string userId, string appBaseUrl, string apiBaseUrl)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup).ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == tapId);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Equipment not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(equipment, userId);
        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, null, "Access denied.");
        }

        if (equipment.Type != EquipmentType.Tap)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Equipment is not a tap.");
        }

        if (!equipment.DisplayLinkEnabled || string.IsNullOrEmpty(equipment.DisplayTokenProtected))
        {
            return (EquipmentAccessResult.NotFound, null, "Tap display link is not enabled.");
        }

        var plainToken = BackupSecretProtector.UnprotectServerSecret(equipment.DisplayTokenProtected, _displayProtector);
        if (string.IsNullOrEmpty(plainToken))
        {
            return (EquipmentAccessResult.NotFound, null, "Failed to decrypt tap display token.");
        }

        var (cleanApp, cleanApi) = await ResolveNetworkBaseUrlsAsync(userId, appBaseUrl, apiBaseUrl);
        var link = new TapDisplayLinkDto(
            ManifestUrl: $"{cleanApi}/api/v1/tap/{plainToken}",
            ImageUrl: $"{cleanApi}/api/v1/tap/{plainToken}/image",
            KioskUrl: $"{cleanApp}/tap/{plainToken}"
        );

        return (EquipmentAccessResult.Success, link, null);
    }

    public async Task<(EquipmentAccessResult Result, TapDisplayLinkDto? Link, string? ErrorMessage)> EnableOrRegenerateTapDisplayLinkAsync(
        Guid tapId, string userId, string appBaseUrl, string apiBaseUrl)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup).ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == tapId);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, null, "Equipment not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(equipment, userId);
        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, null, "Access denied.");
        }

        if (equipment.Type != EquipmentType.Tap)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, null, "Equipment is not a tap.");
        }

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var plainToken = Convert.ToHexString(tokenBytes).ToLowerInvariant();
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plainToken))).ToLowerInvariant();
        var protectedToken = BackupSecretProtector.ProtectServerSecret(plainToken, _displayProtector);

        equipment.DisplayLinkEnabled = true;
        equipment.DisplayTokenHash = tokenHash;
        equipment.DisplayTokenProtected = protectedToken;
        equipment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        var (cleanApp, cleanApi) = await ResolveNetworkBaseUrlsAsync(userId, appBaseUrl, apiBaseUrl);
        var link = new TapDisplayLinkDto(
            ManifestUrl: $"{cleanApi}/api/v1/tap/{plainToken}",
            ImageUrl: $"{cleanApi}/api/v1/tap/{plainToken}/image",
            KioskUrl: $"{cleanApp}/tap/{plainToken}"
        );

        return (EquipmentAccessResult.Success, link, null);
    }

    public async Task<(EquipmentAccessResult Result, string? ErrorMessage)> RevokeTapDisplayLinkAsync(
        Guid tapId, string userId)
    {
        var equipment = await _db.Equipment
            .Include(e => e.BrewerySetup).ThenInclude(s => s!.Members)
            .FirstOrDefaultAsync(e => e.Id == tapId);

        if (equipment == null || !EquipmentAccessHelper.IsMember(equipment, userId))
        {
            return (EquipmentAccessResult.NotFound, "Equipment not found.");
        }

        var isOwner = EquipmentAccessHelper.IsOwner(equipment, userId);
        var isBrewer = EquipmentAccessHelper.IsBrewer(equipment, userId);
        if (!isOwner && !isBrewer)
        {
            return (EquipmentAccessResult.Forbidden, "Access denied.");
        }

        if (equipment.Type != EquipmentType.Tap)
        {
            return (EquipmentAccessResult.InvalidTapAssignment, "Equipment is not a tap.");
        }

        equipment.DisplayLinkEnabled = false;
        equipment.DisplayTokenHash = null;
        equipment.DisplayTokenProtected = null;
        equipment.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return (EquipmentAccessResult.Success, null);
    }

    private async Task<(string AppBaseUrl, string ApiBaseUrl)> ResolveNetworkBaseUrlsAsync(string userId, string fallbackAppBaseUrl, string fallbackApiBaseUrl)
    {
        var userNetwork = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.AppBaseUrl, u.WebhookBaseUrl })
            .FirstOrDefaultAsync();

        var appBase = !string.IsNullOrWhiteSpace(userNetwork?.AppBaseUrl)
            ? userNetwork.AppBaseUrl.TrimEnd('/')
            : fallbackAppBaseUrl.TrimEnd('/');

        string apiBase;
        if (!string.IsNullOrWhiteSpace(userNetwork?.WebhookBaseUrl))
        {
            apiBase = userNetwork.WebhookBaseUrl.TrimEnd('/');
        }
        else if (!string.IsNullOrWhiteSpace(userNetwork?.AppBaseUrl) &&
                 !userNetwork.AppBaseUrl.Contains("localhost") &&
                 !userNetwork.AppBaseUrl.Contains("127.0.0.1"))
        {
            apiBase = userNetwork.AppBaseUrl.Contains(":3000")
                ? userNetwork.AppBaseUrl.Replace(":3000", ":5000").TrimEnd('/')
                : userNetwork.AppBaseUrl.TrimEnd('/');
        }
        else
        {
            apiBase = fallbackApiBaseUrl.TrimEnd('/');
        }

        return (appBase, apiBase);
    }

    public async Task<(TapDisplayManifestDto? Manifest, string ETag)?> GetTapManifestByTokenAsync(
        string token, string apiBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim().ToLowerInvariant()))).ToLowerInvariant();

        var equipment = await _db.Equipment
            .AsNoTracking()
            .Include(e => e.User)
            .Include(e => e.AssignedBatch)
                .ThenInclude(b => b!.Recipe)
                    .ThenInclude(r => r!.Label)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
                    .ThenInclude(b => b!.Recipe)
                        .ThenInclude(r => r!.Label)
            .FirstOrDefaultAsync(e => e.DisplayTokenHash == hash && e.DisplayLinkEnabled && e.Type == EquipmentType.Tap);

        if (equipment == null) return null;

        var effectiveBatch = equipment.AssignedKeg?.AssignedBatch ?? equipment.AssignedBatch;
        var status = effectiveBatch != null ? "Serving" : "Empty";
        var shape = equipment.Subtype == EquipmentSubtype.RoundDisplayTap ? "Round" : "Rectangular";
        var w = equipment.DisplayWidthPx ?? (equipment.Subtype == EquipmentSubtype.RoundDisplayTap ? 480 : 800);
        var h = equipment.DisplayHeightPx ?? (equipment.Subtype == EquipmentSubtype.RoundDisplayTap ? 480 : 480);
        var beerName = effectiveBatch != null
            ? (effectiveBatch.Recipe?.Name ?? effectiveBatch.Name)
            : null;

        // Master Brewer rule: actual measured ABV only
        var actualAbv = effectiveBatch?.AlcoholByVolume;
        if (!actualAbv.HasValue && effectiveBatch?.MeasuredOg.HasValue == true)
        {
            var fg = effectiveBatch.MeasuredFg ?? effectiveBatch.CurrentGravity;
            if (fg.HasValue && effectiveBatch.MeasuredOg.Value > fg.Value)
            {
                actualAbv = BrewingCalculator.CalculateActualAbv(effectiveBatch.MeasuredOg.Value, fg.Value);
            }
        }
        if (actualAbv.HasValue && actualAbv.Value <= 0m)
        {
            actualAbv = null;
        }

        string? kegName = equipment.AssignedKeg?.Name;
        string? kegFillLevel = null;
        decimal? kegCapacity = null;
        decimal? kegRemaining = null;

        if (equipment.AssignedKeg != null)
        {
            var cap = equipment.AssignedKeg.CapacityLiters;
            var rem = equipment.AssignedKeg.CurrentVolumeLiters;
            var pct = cap > 0 ? Math.Round(Math.Clamp((rem / cap) * 100m, 0m, 100m), 0) : 0m;
            kegFillLevel = $"{pct:0}%";
            kegCapacity = cap;
            kegRemaining = rem;
        }
        else if (equipment.AssignedBatch != null)
        {
            kegFillLevel = "N/A";
        }

        decimal? temperatureC = equipment.AssignedKeg?.CurrentTemperatureC;

        var labelVersion = effectiveBatch != null
            ? $"{effectiveBatch.Id}:{effectiveBatch.Recipe?.Label?.Version ?? 0}:{actualAbv}:{equipment.UpdatedAt.Ticks}:{kegFillLevel}:{temperatureC}"
            : $"empty:{equipment.UpdatedAt.Ticks}:{temperatureC}";

        var etag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(labelVersion))).ToLowerInvariant()}\"";

        string effectiveApiBase;
        if (!string.IsNullOrWhiteSpace(equipment.User?.WebhookBaseUrl))
        {
            effectiveApiBase = equipment.User.WebhookBaseUrl.TrimEnd('/');
        }
        else if (!string.IsNullOrWhiteSpace(equipment.User?.AppBaseUrl) &&
                 !equipment.User.AppBaseUrl.Contains("localhost") &&
                 !equipment.User.AppBaseUrl.Contains("127.0.0.1"))
        {
            effectiveApiBase = equipment.User.AppBaseUrl.Contains(":3000")
                ? equipment.User.AppBaseUrl.Replace(":3000", ":5000").TrimEnd('/')
                : equipment.User.AppBaseUrl.TrimEnd('/');
        }
        else
        {
            effectiveApiBase = apiBaseUrl.TrimEnd('/');
        }

        var imageUrl = $"{effectiveApiBase}/api/v1/tap/{token.Trim().ToLowerInvariant()}/image";

        var manifest = new TapDisplayManifestDto(
            Status: status,
            Shape: shape,
            WidthPx: w,
            HeightPx: h,
            BeerName: beerName,
            ActualAbv: actualAbv,
            LabelVersion: labelVersion,
            ImageUrl: imageUrl,
            KegName: kegName,
            KegFillLevel: kegFillLevel,
            KegCapacityLiters: kegCapacity,
            KegRemainingLiters: kegRemaining,
            TemperatureC: temperatureC
        );

        return (manifest, etag);
    }

    public async Task<(byte[]? Bytes, string ContentType, string ETag)?> RenderTapImageByTokenAsync(
        string token, string? format, bool abv = true)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim().ToLowerInvariant()))).ToLowerInvariant();

        var equipment = await _db.Equipment
            .AsNoTracking()
            .Include(e => e.AssignedBatch)
                .ThenInclude(b => b!.Recipe)
                    .ThenInclude(r => r!.Label)
            .Include(e => e.AssignedKeg)
                .ThenInclude(k => k!.AssignedBatch)
                    .ThenInclude(b => b!.Recipe)
                        .ThenInclude(r => r!.Label)
            .FirstOrDefaultAsync(e => e.DisplayTokenHash == hash && e.DisplayLinkEnabled && e.Type == EquipmentType.Tap);

        if (equipment == null) return null;

        var effectiveBatch = equipment.AssignedKeg?.AssignedBatch ?? equipment.AssignedBatch;

        var isRound = equipment.Subtype == EquipmentSubtype.RoundDisplayTap;
        var targetW = equipment.DisplayWidthPx ?? (isRound ? 480 : 800);
        var targetH = equipment.DisplayHeightPx ?? (isRound ? 480 : 480);
        var targetFormat = format?.Trim().ToLowerInvariant() is "png" or "jpeg" or "jpg" ? format.Trim().ToLowerInvariant() : "webp";

        byte[] masterBytes;
        LabelCrop crop;
        string assetSha;

        if (effectiveBatch?.Recipe?.Label != null)
        {
            var lbl = effectiveBatch.Recipe.Label;
            masterBytes = lbl.ImageData;
            crop = isRound ? lbl.RoundCrop : lbl.RectCrop;
            assetSha = lbl.Sha256;
        }
        else
        {
            var (genBytes, genType, genW, genH, genSha) = DefaultLabelGenerator.GenerateDefaultLabel();
            var defaultAsset = await _db.SystemAssets.FirstOrDefaultAsync(a => a.Key == DefaultLabelGenerator.DefaultAssetKey);
            if (defaultAsset == null)
            {
                defaultAsset = new SystemAsset
                {
                    Key = DefaultLabelGenerator.DefaultAssetKey,
                    ImageData = genBytes,
                    ContentType = genType,
                    WidthPx = genW,
                    HeightPx = genH,
                    Sha256 = genSha,
                    UpdatedAt = DateTime.UtcNow
                };
                _db.SystemAssets.Add(defaultAsset);
                await _db.SaveChangesAsync();
            }
            else if (defaultAsset.Sha256 != genSha)
            {
                defaultAsset.ImageData = genBytes;
                defaultAsset.ContentType = genType;
                defaultAsset.WidthPx = genW;
                defaultAsset.HeightPx = genH;
                defaultAsset.Sha256 = genSha;
                defaultAsset.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }

            masterBytes = defaultAsset.ImageData;
            crop = isRound ? LabelCrop.Default : new LabelCrop(0m, 0.21875m, 1m, 0.5625m);
            assetSha = defaultAsset.Sha256;
        }

        // Master Brewer rule: only actual measured ABV from batch
        string? abvText = null;
        if (abv && effectiveBatch != null)
        {
            var actualAbv = effectiveBatch.AlcoholByVolume;
            if (!actualAbv.HasValue && effectiveBatch.MeasuredOg.HasValue)
            {
                var fg = effectiveBatch.MeasuredFg ?? effectiveBatch.CurrentGravity;
                if (fg.HasValue && effectiveBatch.MeasuredOg.Value > fg.Value)
                {
                    actualAbv = BrewingCalculator.CalculateActualAbv(effectiveBatch.MeasuredOg.Value, fg.Value);
                }
            }

            if (actualAbv.HasValue && actualAbv.Value > 0m)
            {
                abvText = FormattableString.Invariant($"{actualAbv.Value:0.0}% ABV");
            }
        }

        var cacheKey = $"tap:{equipment.Id}:{assetSha}:{targetW}x{targetH}:{targetFormat}:{isRound}:{abvText}";
        var etag = $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))).ToLowerInvariant()}\"";

        if (_cache != null && _cache.TryGetValue(cacheKey, out byte[]? cachedBytes) && cachedBytes != null)
        {
            return (cachedBytes, GetMimeType(targetFormat), etag);
        }

        if (_imageProcessor == null)
        {
            return null;
        }

        var rendered = _imageProcessor.RenderRendition(masterBytes, crop, targetW, targetH, targetFormat, isRound: isRound, abvOverlay: abvText);
        _cache?.Set(cacheKey, rendered, new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(10),
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
        });

        return (rendered, GetMimeType(targetFormat), etag);
    }

    private static string GetMimeType(string format) => format switch
    {
        "png" => "image/png",
        "jpeg" or "jpg" => "image/jpeg",
        "webp" or _ => "image/webp"
    };

    public static string GenerateConnectionToken()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    public static string HashConnectionToken(string plainToken)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plainToken.Trim()))).ToLowerInvariant();
    }

    private static string EscapeLikePattern(string value)
    {
        return value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }

    public static string NormalizeEquipmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        return MultipleWhitespaceRegex.Replace(name.Trim(), " ");
    }
}