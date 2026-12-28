//-----------------------------------------------------------------------
// <copyright file="PricingService.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

namespace Akka.AspNetCore.MinimalApi.Carts;

/// <summary>
/// An ordinary DI service that <see cref="CartActor"/> takes through its constructor.
/// </summary>
public interface IPricingService
{
    bool TryGetUnitPrice(string sku, out decimal unitPrice);
}

/// <summary>
/// Stateless and thread-safe, so it's registered as a singleton and actors can hold it for their whole lifetime.
/// In a real application this would read from a catalog database or a pricing API.
/// </summary>
public sealed class CatalogPricingService : IPricingService
{
    private static readonly IReadOnlyDictionary<string, decimal> Catalog =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["akka-mug"] = 12.50m,
            ["akka-hoodie"] = 45.00m,
            ["akka-stickers"] = 3.25m,
        };

    public bool TryGetUnitPrice(string sku, out decimal unitPrice) => Catalog.TryGetValue(sku, out unitPrice);
}
