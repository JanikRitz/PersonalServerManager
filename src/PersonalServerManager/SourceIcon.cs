using System.Reflection;
using MudBlazor;

namespace PersonalServerManager;

public readonly record struct SourceIconDescriptor(bool IsMaterial, string Value);

public static class SourceIcon
{
    private static readonly IReadOnlyDictionary<string, string> MaterialIcons = typeof(Icons.Material.Outlined)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(string))
        .Select(field => (field.Name, Value: (string)field.GetValue(null)!))
        .Concat(typeof(Icons.Material.Outlined).GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(property => property.PropertyType == typeof(string) && property.GetIndexParameters().Length == 0)
            .Select(property => (property.Name, Value: (string)property.GetValue(null)!)))
        .GroupBy(icon => icon.Name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);

    public static SourceIconDescriptor Resolve(string? custom, string defaultMaterialName)
    {
        var value = string.IsNullOrWhiteSpace(custom) ? defaultMaterialName : custom.Trim();
        const string prefix = "Material.Outlined.";
        var name = value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? value[prefix.Length..] : value;
        return MaterialIcons.TryGetValue(name, out var icon)
            ? new SourceIconDescriptor(true, icon)
            : new SourceIconDescriptor(false, string.IsNullOrWhiteSpace(custom) ? value : custom);
    }
}
