using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// What a product change on the console means for the machine's recipe (Settings › Machine link, "offer to load its
/// machine recipe"): the recipe number in the product's detail, and the command that loads it through the profile's
/// Recipe row; or why nothing is loaded.
/// </summary>
public static class MachineRecipe
{
    /// <summary>The outcome: <see cref="Command"/> to offer, or <see cref="Message"/> saying why not (null: say nothing).</summary>
    public sealed record Offer(MachineCommand? Command, long? Recipe, string? Message);

    /// <summary>
    /// The offer for <paramref name="product"/>. A profile keeping its recipes in Smart Track (<see cref="MachineRecipes.Kept"/>)
    /// loads the recipe of that number from <paramref name="recipes"/>; otherwise only the number is written, for the HMI.
    /// </summary>
    public static Offer For(MachineOptions options, MachineProfile profile, ProductResponse product, IEnumerable<CustomFieldResponse> fields,
        IReadOnlyList<MachineRecipeEntry>? recipes = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(fields);
        if (!options.RecipeFollowsProduct)
        {
            return new(null, null, null);
        }

        if (profile.Items.FirstOrDefault(item => item.Kind == MachineItemKind.Recipe) is not { } row)
        {
            return new(null, null, $"Machine recipe not loaded: the machine profile \"{profile.Name}\" has no Recipe row.");
        }

        if (!options.ControlEnabled)
        {
            return new(null, null, "Machine recipe not loaded: operating the machine is off (Settings › Machine link).");
        }

        // The newest enabled detail of this product with that name, as the PROFILES page shows it.
        var detail = fields.Where(field => field.Scope == "PRODUCT" && field.TargetId == product.Id && field.Enabled
                                           && string.Equals(field.Name, options.RecipeDetail, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(field => field.CreatedAt).ThenByDescending(field => field.Id).FirstOrDefault();
        if (detail is null || detail.Value.Trim().Length == 0)
        {
            return new(null, null, $"Product {product.Code} has no {options.RecipeDetail} detail: the machine recipe was not changed.");
        }

        if (!long.TryParse(detail.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var recipe))
        {
            return new(null, null, $"Product {product.Code}'s {options.RecipeDetail} is \"{detail.Value}\", not a recipe number: the machine recipe was not changed.");
        }

        if (MachineRecipes.Kept(profile))
        {
            if (recipe is < MachineRecipes.MinNumber or > MachineRecipes.MaxNumber
                || recipes?.FirstOrDefault(entry => entry.Number == recipe) is not { } entry)
            {
                return new(null, recipe, $"Machine recipe {recipe} not loaded: there is no recipe {recipe} in Smart Track (RECIPE on the MACHINE page).");
            }

            var (load, loadProblem) = MachineRecipes.Load(profile, entry);
            return load is null ? new(null, recipe, $"Machine recipe {recipe} not loaded: {loadProblem}") : new(load, recipe, null);
        }

        var (command, problem) = MachineCommand.Set(row, recipe);
        return command is null
            ? new(null, recipe, $"Machine recipe {recipe} not loaded: {problem}")
            : new(command, recipe, null);
    }
}
