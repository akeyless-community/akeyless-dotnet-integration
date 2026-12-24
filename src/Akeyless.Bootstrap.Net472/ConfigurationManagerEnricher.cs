using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Configuration;
using System.Reflection;

namespace Akeyless.Bootstrap
{
    /// <summary>
    /// Applies resolved secret values onto <see cref="ConfigurationManager"/> so existing application code
    /// can keep using standard configuration APIs after startup enrichment.
    /// </summary>
    internal static class ConfigurationManagerEnricher
    {
        private const string ConnectionStringsPrefix = "ConnectionStrings:";

        // Runtime configuration is locked by a private flag with no public switch. .NET Framework is in maintenance,
        // so the field is stable; if it is ever missing, AppConfiguration still serves the value.
        private static readonly FieldInfo ElementReadOnlyField =
            typeof(ConfigurationElement).GetField("_bReadOnly", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly PropertyInfo CollectionReadOnlyProperty =
            typeof(NameObjectCollectionBase).GetProperty("IsReadOnly", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// Overwrites <c>akeyless://</c> placeholders in the in-memory <see cref="ConfigurationManager"/>; nothing is
        /// written to disk. A key that cannot be updated stays available via <see cref="AppConfiguration"/>.
        /// </summary>
        internal static void ApplyResolvedValues(IReadOnlyDictionary<string, string> resolved)
        {
            if (resolved == null || resolved.Count == 0)
            {
                return;
            }

            var appSettings = 0;
            var connectionStrings = 0;
            foreach (var pair in resolved)
            {
                try
                {
                    if (!pair.Key.StartsWith(ConnectionStringsPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        SetAppSetting(pair.Key, pair.Value);
                        appSettings++;
                    }
                    else if (SetConnectionString(pair.Key.Substring(ConnectionStringsPrefix.Length), pair.Value))
                    {
                        connectionStrings++;
                    }
                }
                catch (Exception ex)
                {
                    AkeylessIntegrationLog.Warning(
                        "ConfigurationManager still returns the reference for '" + pair.Key +
                        "'; read it through AppConfiguration. Cause: " + ex.GetType().Name);
                }
            }

            AkeylessIntegrationLog.Info(
                "Configuration enrichment applied: appSettings=" + appSettings +
                ", connectionStrings=" + connectionStrings +
                ", totalBindings=" + resolved.Count + ".");
        }

        private static bool SetConnectionString(string name, string value)
        {
            var settings = ConfigurationManager.ConnectionStrings[name];
            if (settings == null)
            {
                return false;
            }

            var locked = settings.IsReadOnly();
            if (locked)
            {
                if (ElementReadOnlyField == null)
                {
                    throw new NotSupportedException("Connection strings are read-only.");
                }

                ElementReadOnlyField.SetValue(settings, false);
            }

            try
            {
                settings.ConnectionString = value;
            }
            finally
            {
                if (locked)
                {
                    ElementReadOnlyField.SetValue(settings, true);
                }
            }

            return true;
        }

        private static void SetAppSetting(string key, string value)
        {
            var settings = ConfigurationManager.AppSettings;
            var locked = CollectionReadOnlyProperty != null && (bool)CollectionReadOnlyProperty.GetValue(settings);
            if (locked)
            {
                CollectionReadOnlyProperty.SetValue(settings, false);
            }

            try
            {
                settings[key] = value;
            }
            finally
            {
                if (locked)
                {
                    CollectionReadOnlyProperty.SetValue(settings, true);
                }
            }
        }
    }
}
