using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace TextureReplacement
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.texturereplacement.valheim";
        public const string PluginName = "Texture Replacement";
        public const string PluginVersion = "0.1.0";

        internal static ManualLogSource Log;

        private ConfigEntry<string> _captureExportRoot;
        private ConfigEntry<float> _scanInterval;
        private ConfigEntry<bool> _logEachReplacement;

        private ReplacementService _service;
        private float _nextScan;
        private bool _initialized;

        private void Awake()
        {
            Log = Logger;

            string defaultRoot = Path.Combine(
                Paths.PluginPath,
                "TextureCapture",
                "Exports");

            _captureExportRoot = Config.Bind(
                "Paths",
                "CaptureExportRoot",
                defaultRoot,
                "Cartella Exports prodotta da Texture Capture.");

            _scanInterval = Config.Bind(
                "Performance",
                "ScanIntervalSeconds",
                2.5f,
                "Intervallo in secondi tra le scansioni dei Renderer caricati.");

            _logEachReplacement = Config.Bind(
                "Logging",
                "LogEachReplacement",
                true,
                "Scrive nel log ogni nuova proprietà materiale sostituita.");

            Logger.LogInfo(
                "Texture Replacement " + PluginVersion + " caricato. " +
                "Le sostituzioni vengono lette da Exports/Replacements.");
        }

        private void Start()
        {
            string root = _captureExportRoot.Value;
            if (string.IsNullOrEmpty(root))
            {
                Logger.LogError("CaptureExportRoot è vuoto. Plugin non inizializzato.");
                return;
            }

            try
            {
                _service = new ReplacementService(
                    root,
                    Logger,
                    _logEachReplacement.Value);

                _initialized = _service.Initialize();
                _nextScan = Time.unscaledTime + 1f;
            }
            catch (Exception ex)
            {
                Logger.LogError("Inizializzazione Texture Replacement fallita: " + ex);
            }
        }

        private void Update()
        {
            if (_service == null)
                return;

            float interval = Mathf.Max(0.5f, _scanInterval.Value);
            if (Time.unscaledTime < _nextScan)
                return;

            _nextScan = Time.unscaledTime + interval;

            try
            {
                if (!_initialized)
                {
                    _initialized = _service.Initialize();
                    if (_initialized)
                        return;
                }
                else
                {
                    _service.ScanLoadedRenderers();
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Errore durante l'esecuzione Texture Replacement: " + ex);
            }
        }

        private void OnDestroy()
        {
            if (_service != null)
            {
                _service.Dispose();
                _service = null;
            }
        }
    }
}
