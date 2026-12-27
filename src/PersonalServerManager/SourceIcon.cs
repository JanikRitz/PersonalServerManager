using System.Reflection;
using System.Text.RegularExpressions;
using MudBlazor;

namespace PersonalServerManager;

public enum SourceIconKind { Image, Material, Text }

public readonly record struct SourceIconDescriptor(SourceIconKind Kind, string Value);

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

    public static SourceIconDescriptor Resolve(string? custom, string defaultIcon)
    {
        if (string.IsNullOrWhiteSpace(custom))
            return new SourceIconDescriptor(SourceIconKind.Image, defaultIcon);

        if (custom.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || custom.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || custom.StartsWith("/", StringComparison.Ordinal)
            || Regex.IsMatch(custom, @"^[^\\/]+\.(svg|png|ico|jpg|jpeg|webp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return new SourceIconDescriptor(SourceIconKind.Image, custom);

        var value = custom.Trim();
        const string prefix = "Material.Outlined.";
        var name = value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? value[prefix.Length..] : value;
        return MaterialIcons.TryGetValue(name, out var icon)
            ? new SourceIconDescriptor(SourceIconKind.Material, icon)
            : new SourceIconDescriptor(SourceIconKind.Text, custom);
    }
}
