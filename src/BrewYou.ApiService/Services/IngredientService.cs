using BrewYou.ApiService.Common;
using BrewYou.ApiService.Data;
using BrewYou.ApiService.Data.Entities;
using BrewYou.ApiService.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BrewYou.ApiService.Services;

public enum IngredientOperationResult
{
    Success,
    DuplicateName,
    QuotaExceeded,
    NotFound,
    Forbidden,
    Conflict,
    CatalogItemImmutable
}

public interface IIngredientService
{
    Task<(List<IngredientDto> Items, PaginationMeta Pagination)> GetIngredientsAsync(
        string? userId,
        IngredientType? type,
        string? search,
        int page,
        int limit,
        bool? inStock = null,
        bool? customOnly = null,
        FermentableCategory? fermentableCategory = null);

    Task<IngredientDto?> GetIngredientByIdAsync(Guid id, string? userId);

    Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> CreateIngredientAsync(
        CreateIngredientRequest request,
        string userId);

    Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> UpdateIngredientAsync(
        Guid id,
        UpdateIngredientRequest request,
        string userId);

    Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> UpdateStockAsync(
        Guid id,
        UpdateIngredientStockRequest request,
        string userId);

    Task<(IngredientOperationResult Result, IngredientUsageDto? Usage, string? ErrorMessage)> GetIngredientUsageAsync(
        Guid id,
        string userId);

    Task<(IngredientOperationResult Result, string? ErrorMessage)> DeleteIngredientAsync(
        Guid id,
        string userId,
        bool force = false);
}

public class IngredientService(BrewYouDbContext db) : IIngredientService
{
    public const int MaxCustomIngredientsPerUser = 150;

    public async Task<(List<IngredientDto> Items, PaginationMeta Pagination)> GetIngredientsAsync(
        string? userId,
        IngredientType? type,
        string? search,
        int page,
        int limit,
        bool? inStock = null,
        bool? customOnly = null,
        FermentableCategory? fermentableCategory = null)
    {
        page = Math.Max(1, page);
        limit = Math.Clamp(limit, 1, 250);

        var query = from i in db.Ingredients.AsNoTracking()
                    where i.IsCatalogItem || (userId != null && i.CreatedByUserId == userId)
                    join s in db.IngredientStocks.AsNoTracking().Where(st => st.UserId == userId)
                        on i.Id equals s.IngredientId into stockJoin
                    from st in stockJoin.DefaultIfEmpty()
                    select new
                    {
                        Ingredient = i,
                        Stock = st
                    };

        if (customOnly == true)
        {
            query = query.Where(x => !x.Ingredient.IsCatalogItem && x.Ingredient.CreatedByUserId == userId);
        }

        if (type.HasValue)
        {
            query = query.Where(x => x.Ingredient.Type == type.Value);
        }

        if (fermentableCategory.HasValue)
        {
            query = query.Where(x => x.Ingredient.Type == IngredientType.Fermentable &&
                                     x.Ingredient.FermentableCategory == fermentableCategory.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(x => x.Ingredient.Name.ToLower().Contains(term));
        }

        if (inStock == true)
        {
            query = query.Where(x => x.Stock != null && x.Stock.Amount > 0);
        }

        var total = await query.CountAsync();
        var totalPages = (int)Math.Ceiling(total / (double)limit);

        var rawItems = await query
            .OrderBy(x => x.Ingredient.Name)
            .Skip((page - 1) * limit)
            .Take(limit)
            .ToListAsync();

        var items = rawItems.Select(x =>
        {
            var i = x.Ingredient;
            var defaultUnit = i.Type == IngredientType.Fermentable ? "kg" : "g";
            var stockAmount = x.Stock?.Amount ?? 0.0m;
            var stockUnit = x.Stock != null && !string.IsNullOrWhiteSpace(x.Stock.Unit) ? x.Stock.Unit : defaultUnit;
            return MapToIngredientDto(i, stockAmount, stockUnit);
        }).ToList();

        var meta = new PaginationMeta(page, limit, total, totalPages);
        return (items, meta);
    }

    public async Task<IngredientDto?> GetIngredientByIdAsync(Guid id, string? userId)
    {
        var ingredient = await db.Ingredients.FindAsync(id);
        if (ingredient == null)
        {
            return null;
        }

        if (!ingredient.IsCatalogItem && (userId == null || ingredient.CreatedByUserId != userId))
        {
            return null;
        }

        var stock = userId != null
            ? await db.IngredientStocks.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.IngredientId == id)
            : null;

        var defaultUnit = ingredient.Type == IngredientType.Fermentable ? "kg" : "g";
        var stockAmount = stock?.Amount ?? 0.0m;
        var stockUnit = stock != null && !string.IsNullOrWhiteSpace(stock.Unit) ? stock.Unit : defaultUnit;

        return MapToIngredientDto(ingredient, stockAmount, stockUnit);
    }

    public async Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> CreateIngredientAsync(
        CreateIngredientRequest request,
        string userId)
    {
        var count = await db.Ingredients.CountAsync(i => i.CreatedByUserId == userId);
        if (count >= MaxCustomIngredientsPerUser)
        {
            return (IngredientOperationResult.QuotaExceeded, null, $"Custom ingredient limit reached (max {MaxCustomIngredientsPerUser} items).");
        }

        var trimmedName = request.Name.Trim();
        var exists = await db.Ingredients.AnyAsync(i =>
            (i.IsCatalogItem || i.CreatedByUserId == userId) &&
            i.Name.ToLower() == trimmedName.ToLower());
        if (exists)
        {
            return (IngredientOperationResult.DuplicateName, null, "An ingredient with this name already exists in your catalog.");
        }

        decimal? potentialGravity = null;
        decimal? colorSrm = null;
        decimal? alphaAcidPercent = null;
        decimal? attenuationPercent = null;
        FermentableCategory? fermentableCategory = null;
        decimal? fermentabilityPercent = null;

        switch (request.Type)
        {
            case IngredientType.Fermentable:
                potentialGravity = request.PotentialGravity;
                colorSrm = request.ColorSrm;
                fermentableCategory = request.FermentableCategory ?? FermentableCategory.Grain;
                fermentabilityPercent = request.FermentabilityPercent;
                break;
            case IngredientType.Hop:
                alphaAcidPercent = request.AlphaAcidPercent;
                break;
            case IngredientType.Yeast:
                attenuationPercent = request.AttenuationPercent;
                break;
            case IngredientType.Other:
                break;
        }

        var ingredient = new Ingredient
        {
            Name = trimmedName,
            Type = request.Type,
            PotentialGravity = potentialGravity,
            ColorSrm = colorSrm,
            FermentableCategory = fermentableCategory,
            FermentabilityPercent = fermentabilityPercent,
            AlphaAcidPercent = alphaAcidPercent,
            AttenuationPercent = attenuationPercent,
            Form = string.IsNullOrWhiteSpace(request.Form) ? null : request.Form.Trim(),
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            IsCatalogItem = false,
            CreatedByUserId = userId
        };

        db.Ingredients.Add(ingredient);

        var defaultUnit = request.Type == IngredientType.Fermentable ? "kg" : "g";
        var stockAmount = request.InitialStock.HasValue && request.InitialStock.Value > 0 ? request.InitialStock.Value : 0.0m;
        var stockUnit = !string.IsNullOrWhiteSpace(request.StockUnit) ? request.StockUnit.Trim() : defaultUnit;

        if (stockAmount > 0)
        {
            var stock = new IngredientStock
            {
                UserId = userId,
                IngredientId = ingredient.Id,
                Amount = stockAmount,
                Unit = stockUnit,
                UpdatedAt = DateTime.UtcNow
            };
            db.IngredientStocks.Add(stock);
        }

        await db.SaveChangesAsync();

        var dto = MapToIngredientDto(ingredient, stockAmount, stockUnit);

        return (IngredientOperationResult.Success, dto, null);
    }

    public async Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> UpdateStockAsync(
        Guid id,
        UpdateIngredientStockRequest request,
        string userId)
    {
        var ingredient = await db.Ingredients.FindAsync(id);
        if (ingredient == null || (!ingredient.IsCatalogItem && ingredient.CreatedByUserId != userId))
        {
            return (IngredientOperationResult.NotFound, null, "Ingredient not found.");
        }

        var stock = await db.IngredientStocks.FirstOrDefaultAsync(s => s.UserId == userId && s.IngredientId == id);
        var defaultUnit = ingredient.Type == IngredientType.Fermentable ? "kg" : "g";
        var unit = !string.IsNullOrWhiteSpace(request.Unit)
            ? request.Unit.Trim()
            : (stock?.Unit ?? defaultUnit);

        var amount = Math.Max(0.0m, request.Amount);

        if (stock == null)
        {
            stock = new IngredientStock
            {
                UserId = userId,
                IngredientId = id,
                Amount = amount,
                Unit = unit,
                UpdatedAt = DateTime.UtcNow
            };
            db.IngredientStocks.Add(stock);
        }
        else
        {
            stock.Amount = amount;
            stock.Unit = unit;
            stock.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync();

        var dto = MapToIngredientDto(ingredient, stock.Amount, stock.Unit);

        return (IngredientOperationResult.Success, dto, null);
    }

    public async Task<(IngredientOperationResult Result, IngredientUsageDto? Usage, string? ErrorMessage)> GetIngredientUsageAsync(
        Guid id,
        string userId)
    {
        var ingredient = await db.Ingredients.FindAsync(id);
        if (ingredient == null)
        {
            return (IngredientOperationResult.NotFound, null, "Ingredient not found.");
        }

        if (ingredient.IsCatalogItem)
        {
            return (IngredientOperationResult.CatalogItemImmutable, null, "Catalog ingredients cannot be deleted.");
        }

        if (ingredient.CreatedByUserId != userId)
        {
            return (IngredientOperationResult.Forbidden, null, "You do not have permission to access this ingredient.");
        }

        var recipes = await db.RecipeIngredients
            .AsNoTracking()
            .Where(ri => ri.IngredientId == id)
            .Select(ri => new IngredientUsageRecipeDto(ri.RecipeId, ri.Recipe != null ? ri.Recipe.Name : "Recipe"))
            .Distinct()
            .ToListAsync();

        var usage = new IngredientUsageDto(
            ingredient.Id,
            ingredient.Name,
            recipes.Count,
            recipes
        );

        return (IngredientOperationResult.Success, usage, null);
    }

    public async Task<(IngredientOperationResult Result, IngredientDto? Ingredient, string? ErrorMessage)> UpdateIngredientAsync(
        Guid id,
        UpdateIngredientRequest request,
        string userId)
    {
        var ingredient = await db.Ingredients.FindAsync(id);
        if (ingredient == null)
        {
            return (IngredientOperationResult.NotFound, null, "Ingredient not found.");
        }

        if (ingredient.IsCatalogItem)
        {
            return (IngredientOperationResult.CatalogItemImmutable, null, "Catalog ingredients cannot be modified.");
        }

        if (ingredient.CreatedByUserId != userId)
        {
            return (IngredientOperationResult.Forbidden, null, "You do not have permission to modify this ingredient.");
        }

        var trimmedName = request.Name.Trim();
        var duplicateExists = await db.Ingredients.AnyAsync(i =>
            i.Id != id &&
            (i.IsCatalogItem || i.CreatedByUserId == userId) &&
            i.Name.ToLower() == trimmedName.ToLower());

        if (duplicateExists)
        {
            return (IngredientOperationResult.DuplicateName, null, "An ingredient with this name already exists.");
        }

        ingredient.Name = trimmedName;
        ingredient.Type = request.Type;
        ingredient.PotentialGravity = request.Type == IngredientType.Fermentable ? request.PotentialGravity : null;
        ingredient.ColorSrm = request.Type == IngredientType.Fermentable ? request.ColorSrm : null;
        ingredient.FermentableCategory = request.Type == IngredientType.Fermentable
            ? (request.FermentableCategory ?? ingredient.FermentableCategory ?? FermentableCategory.Grain)
            : null;
        ingredient.FermentabilityPercent = request.Type == IngredientType.Fermentable ? request.FermentabilityPercent : null;
        ingredient.AlphaAcidPercent = request.Type == IngredientType.Hop ? request.AlphaAcidPercent : null;
        ingredient.AttenuationPercent = request.Type == IngredientType.Yeast ? request.AttenuationPercent : null;
        ingredient.Description = request.Description?.Trim();
        ingredient.Form = request.Form?.Trim();

        // Recalculate dependent recipes if this custom ingredient is used in recipes
        var affectedRecipeIds = await db.RecipeIngredients
            .Where(ri => ri.IngredientId == id)
            .Select(ri => ri.RecipeId)
            .Distinct()
            .ToListAsync();

        if (affectedRecipeIds.Count > 0)
        {
            List<Recipe> affectedRecipes = await db.Recipes
                .Include(r => r.User)
                .Include(r => r.MashSteps)
                .Include(r => r.Ingredients)
                    .ThenInclude(ri => ri.Ingredient)
                .Where(r => affectedRecipeIds.Contains(r.Id))
                .ToListAsync();

            foreach (Recipe recipe in affectedRecipes)
            {
                BrewingCalculationOptions calcOptions = BuildRecipeCalculationOptions(recipe);
                BrewingCalculationResult calc = BrewingCalculator.Calculate(
                    recipe.BatchSizeLiters,
                    recipe.EfficiencyPercent,
                    recipe.BoilTimeMinutes,
                    recipe.Ingredients,
                    calcOptions
                );

                recipe.OriginalGravity = calc.OriginalGravity;
                recipe.FinalGravity = calc.FinalGravity;
                recipe.AlcoholByVolume = calc.AlcoholByVolume;
                recipe.BitternessIbu = calc.BitternessIbu;
                recipe.ColorSrm = calc.ColorSrm;
                recipe.UpdatedAt = DateTime.UtcNow;
            }
        }

        await db.SaveChangesAsync();

        var stock = await db.IngredientStocks
            .FirstOrDefaultAsync(s => s.UserId == userId && s.IngredientId == ingredient.Id);
        var defaultUnit = ingredient.Type == IngredientType.Fermentable ? "kg" : "g";
        var stockAmount = stock?.Amount ?? 0.0m;
        var stockUnit = stock != null && !string.IsNullOrWhiteSpace(stock.Unit) ? stock.Unit : defaultUnit;

        var dto = MapToIngredientDto(ingredient, stockAmount, stockUnit);

        return (IngredientOperationResult.Success, dto, null);
    }

    private static BrewingCalculationOptions BuildRecipeCalculationOptions(Recipe recipe)
    {
        return new BrewingCalculationOptions(
            BitternessFormula: recipe.User?.PreferredBitternessFormula ?? "Tinseth",
            ColorFormula: recipe.User?.PreferredColorFormula ?? "Morey",
            AbvFormula: recipe.User?.PreferredAbvFormula ?? "Linear",
            MashSteps: recipe.MashSteps.Count > 0
                ? recipe.MashSteps.Select(s => new MashStepTempInput(s.TemperatureC, s.DurationMinutes, s.StepOrder)).ToList()
                : null
        );
    }

    private static IngredientDto MapToIngredientDto(Ingredient ingredient, decimal stockAmount, string stockUnit) =>
        new(
            ingredient.Id,
            ingredient.Name,
            ingredient.Type,
            ingredient.PotentialGravity,
            ingredient.ColorSrm,
            ingredient.AlphaAcidPercent,
            ingredient.AttenuationPercent,
            ingredient.Description,
            ingredient.IsCatalogItem,
            stockAmount,
            stockUnit,
            stockAmount > 0,
            ingredient.Form,
            ingredient.FermentableCategory,
            ingredient.FermentabilityPercent
        );

    public async Task<(IngredientOperationResult Result, string? ErrorMessage)> DeleteIngredientAsync(
        Guid id,
        string userId,
        bool force = false)
    {
        var ingredient = await db.Ingredients.FindAsync(id);
        if (ingredient == null)
        {
            return (IngredientOperationResult.NotFound, "Ingredient not found.");
        }

        if (ingredient.IsCatalogItem)
        {
            return (IngredientOperationResult.CatalogItemImmutable, "Catalog ingredients cannot be deleted.");
        }

        if (ingredient.CreatedByUserId != userId)
        {
            return (IngredientOperationResult.Forbidden, "You do not have permission to delete this ingredient.");
        }

        // 1. Find all RecipeIngredients referencing this ingredient
        var affectedRecipeIngredients = await db.RecipeIngredients
            .Where(ri => ri.IngredientId == id)
            .ToListAsync();

        if (!force && affectedRecipeIngredients.Count > 0)
        {
            return (IngredientOperationResult.Conflict, $"Cannot delete ingredient in use by {affectedRecipeIngredients.Count} recipe(s).");
        }

        var hasActiveBatches = await db.BatchIngredients
            .Include(bi => bi.Batch)
            .AnyAsync(bi => bi.SourceIngredientId == id &&
                            bi.Batch!.Status != BatchStatus.Completed &&
                            bi.Batch.Status != BatchStatus.Archived);

        if (!force && hasActiveBatches)
        {
            return (IngredientOperationResult.Conflict, "Cannot delete ingredient currently used by active batches.");
        }

        var affectedRecipeIds = affectedRecipeIngredients
            .Select(ri => ri.RecipeId)
            .Distinct()
            .ToList();

        // 2. Remove the RecipeIngredient entries
        if (affectedRecipeIngredients.Count > 0)
        {
            db.RecipeIngredients.RemoveRange(affectedRecipeIngredients);
        }

        // 3. For each affected recipe, recalculate metrics using remaining ingredients
        if (affectedRecipeIds.Count > 0)
        {
            List<Recipe> affectedRecipes = await db.Recipes
                .Include(r => r.User)
                .Include(r => r.MashSteps)
                .Include(r => r.Ingredients)
                    .ThenInclude(ri => ri.Ingredient)
                .Where(r => affectedRecipeIds.Contains(r.Id))
                .ToListAsync();

            foreach (Recipe recipe in affectedRecipes)
            {
                // Remaining ingredients excluding the one being deleted
                List<RecipeIngredient> remainingIngredients = recipe.Ingredients
                    .Where(ri => ri.IngredientId != id)
                    .ToList();

                BrewingCalculationOptions calcOptions = BuildRecipeCalculationOptions(recipe);
                BrewingCalculationResult calc = BrewingCalculator.Calculate(
                    recipe.BatchSizeLiters,
                    recipe.EfficiencyPercent,
                    recipe.BoilTimeMinutes,
                    remainingIngredients,
                    calcOptions
                );

                recipe.OriginalGravity = calc.OriginalGravity;
                recipe.FinalGravity = calc.FinalGravity;
                recipe.AlcoholByVolume = calc.AlcoholByVolume;
                recipe.BitternessIbu = calc.BitternessIbu;
                recipe.ColorSrm = calc.ColorSrm;
                recipe.UpdatedAt = DateTime.UtcNow;
            }
        }

        // 4. Remove any IngredientStock for this ingredient
        var stocks = await db.IngredientStocks
            .Where(s => s.IngredientId == id)
            .ToListAsync();
        if (stocks.Count > 0)
        {
            db.IngredientStocks.RemoveRange(stocks);
        }

        // 5. Remove the ingredient itself
        db.Ingredients.Remove(ingredient);

        await db.SaveChangesAsync();

        return (IngredientOperationResult.Success, null);
    }
}