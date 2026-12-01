using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Pricings;

namespace GBA.Ecommerce.Controllers;

public static class ShopProfileView {
    private const string EntityNamespace = "GBA.Domain";

    private static readonly HashSet<Type> ErpOnlyTypes = new() {
        typeof(User),
        typeof(Pricing),
        typeof(ProviderPricing)
    };

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ReferenceProperties = new();

    public static Client Protect(Client client) {
        Protect(client, new HashSet<object>(ReferenceEqualityComparer.Instance));

        return client;
    }

    private static void Protect(object node, HashSet<object> visited) {
        if (node == null || !visited.Add(node)) return;

        switch (node) {
            case Client client:
                client.Comment = null;
                client.Manager = null;
                client.MainManagerId = null;
                client.ClientManagers?.Clear();
                client.ClientContractDocuments?.Clear();
                break;
            case ClientAgreement clientAgreement:
                clientAgreement.ProductGroupDiscounts?.Clear();
                break;
        }

        foreach (PropertyInfo property in ReferenceProperties.GetOrAdd(node.GetType(), FindReferenceProperties)) {
            if (ErpOnlyTypes.Contains(property.PropertyType)) {
                if (property.CanWrite) property.SetValue(node, null);
                continue;
            }

            object value = property.GetValue(node);

            if (value is IEnumerable items) {
                foreach (object item in items.Cast<object>().ToList())
                    if (IsEntity(item)) Protect(item, visited);
            } else if (IsEntity(value)) {
                Protect(value, visited);
            }
        }
    }

    private static PropertyInfo[] FindReferenceProperties(Type type) {
        return type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead &&
                               property.GetIndexParameters().Length == 0 &&
                               !property.PropertyType.IsValueType &&
                               property.PropertyType != typeof(string) &&
                               property.PropertyType != typeof(byte[]))
            .ToArray();
    }

    private static bool IsEntity(object value) {
        return value != null &&
               value.GetType().Namespace?.StartsWith(EntityNamespace, StringComparison.Ordinal) == true;
    }
}
