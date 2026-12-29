#nullable enable
using System;
using System.Globalization;
using System.Text.Json;

namespace Dimensity8300AIO.Shared;

/// <summary>
/// Shared JsonElement settings reader for all 6 AIO module configs.
/// Safely parses Pocket.Patches PatchContext.Settings without throwing on missing or
/// mismatched keys and supports preset-aware overrides cleanly.
/// </summary>
internal static class AioSettings
{
    internal static bool ReadBool(JsonElement settings, string key, bool fallback)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(key, out JsonElement el))
            return fallback;

        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool parsed))
            return parsed;

        return fallback;
    }

    internal static int ReadInt(JsonElement settings, string key, int fallback, int min, int max)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(key, out JsonElement el))
            return Math.Clamp(fallback, min, max);

        if (TryExtractInt(el, out int val))
            return Math.Clamp(val, min, max);

        return Math.Clamp(fallback, min, max);
    }

    internal static int ReadIntWithPresetDefault(
        JsonElement settings,
        string key,
        int presetDefault,
        int manifestDefault,
        string effectivePreset,
        int min,
        int max)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(key, out JsonElement el) || !TryExtractInt(el, out int val))
            return Math.Clamp(presetDefault, min, max);

        if (!string.Equals(effectivePreset, "balanced", StringComparison.OrdinalIgnoreCase) && val == manifestDefault)
            return Math.Clamp(presetDefault, min, max);

        return Math.Clamp(val, min, max);
    }

    internal static string ReadChoice(JsonElement settings, string key, string fallback, params string[] allowed)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return fallback;

        string raw = (el.GetString() ?? string.Empty).Trim();
        for (int i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(raw, allowed[i], StringComparison.OrdinalIgnoreCase))
                return allowed[i];
        }

        return fallback;
    }

    internal static string ReadChoiceWithPresetDefault(
        JsonElement settings,
        string key,
        string presetDefault,
        string manifestDefault,
        string effectivePreset,
        params string[] allowed)
    {
        if (settings.ValueKind != JsonValueKind.Object || !settings.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            return presetDefault;

        string raw = (el.GetString() ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw))
            return presetDefault;

        string? matched = null;
        for (int i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(raw, allowed[i], StringComparison.OrdinalIgnoreCase))
            {
                matched = allowed[i];
                break;
            }
        }

        if (matched is null)
            return presetDefault;

        if (!string.Equals(effectivePreset, "balanced", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(matched, manifestDefault, StringComparison.OrdinalIgnoreCase))
        {
            return presetDefault;
        }

        return matched;
    }

    private static bool TryExtractInt(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out value))
                return true;
            if (el.TryGetDouble(out double d))
            {
                value = (int)Math.Round(d);
                return true;
            }
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string? s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;
        }

        value = 0;
        return false;
    }
}
