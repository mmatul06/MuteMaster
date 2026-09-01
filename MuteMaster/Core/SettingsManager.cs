using MuteMaster.Models;
using System;
using System.IO;
using System.Text.Json;
using Timer = System.Timers.Timer;

namespace MuteMaster.Core
{
    public static class SettingsManager
    {
        private static readonly string SettingsDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuteMaster");

        private static readonly string SettingsPath =
            Path.Combine(SettingsDir, "settings.json");

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        private static readonly object _ioLock = new();

        // Sliders raise a change per pixel of travel; coalesce those into one write.
        private static readonly Timer _saveDebounce = new(400) { AutoReset = false };

        public static AppSettings Current { get; private set; } = new AppSettings();

        static SettingsManager()
        {
            _saveDebounce.Elapsed += (s, e) => Save();
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                {
                    Current = new AppSettings();
                    Save();
                    return;
                }

                string json = File.ReadAllText(SettingsPath);
                Current = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            catch
            {
                Current = new AppSettings();
            }
        }

        public static void Save()
        {
            try
            {
                lock (_ioLock)
                {
                    Directory.CreateDirectory(SettingsDir);
                    string json = JsonSerializer.Serialize(Current, JsonOptions);
                    File.WriteAllText(SettingsPath, json);
                }
            }
            catch { }
        }

        /// <summary>Coalesced save, for controls that fire continuously.</summary>
        public static void SaveDebounced()
        {
            try { _saveDebounce.Stop(); _saveDebounce.Start(); }
            catch { Save(); }
        }

        /// <summary>Write any pending debounced save immediately.</summary>
        public static void Flush()
        {
            try { _saveDebounce.Stop(); } catch { }
            Save();
        }

        public static bool ExportTo(string filePath)
        {
            try
            {
                lock (_ioLock)
                {
                    string json = JsonSerializer.Serialize(Current, JsonOptions);
                    File.WriteAllText(filePath, json);
                }
                return true;
            }
            catch { return false; }
        }

        public static bool ImportFrom(string filePath)
        {
            try
            {
                string json = File.ReadAllText(filePath);
                var imported = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (imported == null) return false;
                Current = imported;
                Save();
                return true;
            }
            catch { return false; }
        }
    }
}
