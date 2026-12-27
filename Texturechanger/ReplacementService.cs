using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Logging;
using UnityEngine;
using Newtonsoft.Json;

namespace TextureReplacement
{
    internal sealed class ReplacementService : IDisposable
    {
        private sealed class BindingInfo
        {
            public string TextureId;
            public string SourceTextureName;
            public string Property;
            public string MaterialName;
            public string ShaderName;
            public string Semantic;
            public int OriginalWidth;
            public int OriginalHeight;
        }

        private sealed class AppliedBinding
        {
            public Material Material;
            public string Property;
            public Texture OriginalTexture;
            public Texture2D ReplacementTexture;
        }

        private static readonly string[] FallbackTextureProperties =
        {
            "_MainTex", "_BaseMap", "_BumpMap", "_NormalMap",
            "_ParallaxMap", "_MetallicGlossMap", "_SpecGlossMap",
            "_OcclusionMap", "_EmissionMap", "_DetailAlbedoMap",
            "_DetailNormalMap", "_DetailMask", "_Splat0", "_Splat1",
            "_Splat2", "_Splat3", "_Control", "_MaskMap"
        };

        private static readonly MethodInfo GetTexturePropertyNamesMethod =
            typeof(Material).GetMethod(
                "GetTexturePropertyNames",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null);

        // ImageConversionModule in Unity 6 references netstandard 2.1.
        // The plugin targets .NET Framework 4.7.2 for the current BepInEx 5 setup,
        // so LoadImage is resolved at runtime rather than referenced at compile time.
        private delegate bool LoadImageInvoker(
            Texture2D texture, byte[] imageBytes, bool markNonReadable);

        private static LoadImageInvoker _loadImageInvoker;
        private static bool _loadImageMethodResolved;

        private readonly string _manifestPath;
        private readonly string _replacementRoot;
        private readonly ManualLogSource _log;
        private readonly bool _logEachReplacement;

        private readonly Dictionary<string, TextureRecord> _textureRecords =
            new Dictionary<string, TextureRecord>(StringComparer.Ordinal);

        private readonly Dictionary<string, List<BindingInfo>> _bindingsBySourceName =
            new Dictionary<string, List<BindingInfo>>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, Texture2D> _replacementTextures =
            new Dictionary<string, Texture2D>(StringComparer.Ordinal);

        private readonly Dictionary<string, AppliedBinding> _appliedBindings =
            new Dictionary<string, AppliedBinding>(StringComparer.Ordinal);

        private readonly HashSet<string> _ambiguityWarnings =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool _initialized;
        private int _scanCount;

        internal ReplacementService(
            string exportRoot,
            ManualLogSource log,
            bool logEachReplacement)
        {
            string fullExportRoot = Path.GetFullPath(exportRoot);
            _manifestPath = Path.Combine(fullExportRoot, "manifest.json");
            _replacementRoot = Path.Combine(fullExportRoot, "Replacements");
            _log = log;
            _logEachReplacement = logEachReplacement;
        }

        internal bool Initialize()
        {
            if (!File.Exists(_manifestPath))
            {
                _log.LogWarning(
                    "Manifest non trovato: " + _manifestPath +
                    ". Esegui prima almeno un'acquisizione con Texture Capture.");
                return false;
            }

            Directory.CreateDirectory(_replacementRoot);

            CaptureManifest manifest;
            try
            {
                string json = File.ReadAllText(_manifestPath);
                manifest = JsonConvert.DeserializeObject<CaptureManifest>(
                    json,
                    new JsonSerializerSettings
                    {
                        MissingMemberHandling = MissingMemberHandling.Ignore,
                        NullValueHandling = NullValueHandling.Include,
                        ObjectCreationHandling = ObjectCreationHandling.Replace
                    });
            }
            catch (Exception ex)
            {
                _log.LogError("Impossibile leggere manifest.json: " + ex.Message);
                return false;
            }

            if (manifest == null)
            {
                _log.LogError("manifest.json non contiene un manifest valido.");
                return false;
            }

            if (manifest.textures == null)
                manifest.textures = new List<TextureRecord>();
            if (manifest.objects == null)
                manifest.objects = new List<ObjectRecord>();

            BuildTextureRecordIndex(manifest);
            BuildBindingIndex(manifest);

            int loaded = LoadReplacementTextures();
            _initialized = true;

            _log.LogInfo(
                "Manifest letto: " + _textureRecords.Count + " texture registrate, " +
                _bindingsBySourceName.Count + " nomi texture indicizzati, " +
                loaded + " immagini sostitutive caricate.");

            if (loaded == 0)
            {
                _log.LogWarning(
                    "Nessuna sostituzione trovata. Inserisci PNG in " +
                    _replacementRoot + " usando il nome <textureId>.png.");
            }

            return true;
        }

        private void BuildTextureRecordIndex(CaptureManifest manifest)
        {
            foreach (TextureRecord record in manifest.textures)
            {
                if (record == null || string.IsNullOrEmpty(record.id))
                    continue;

                if (!_textureRecords.ContainsKey(record.id))
                    _textureRecords.Add(record.id, record);
            }
        }

        private void BuildBindingIndex(CaptureManifest manifest)
        {
            foreach (ObjectRecord objectRecord in manifest.objects)
            {
                if (objectRecord == null || objectRecord.materials == null)
                    continue;

                foreach (MaterialRecord materialRecord in objectRecord.materials)
                {
                    if (materialRecord == null || materialRecord.textures == null)
                        continue;

                    foreach (TextureBindingRecord binding in materialRecord.textures)
                    {
                        if (binding == null ||
                            string.IsNullOrWhiteSpace(binding.sourceTextureName) ||
                            string.IsNullOrWhiteSpace(binding.textureId) ||
                            string.IsNullOrWhiteSpace(binding.property))
                            continue;

                        TextureRecord textureRecord;
                        if (!_textureRecords.TryGetValue(binding.textureId, out textureRecord))
                            continue;

                        string key = NormalizeTextureName(binding.sourceTextureName);
                        List<BindingInfo> list;
                        if (!_bindingsBySourceName.TryGetValue(key, out list))
                        {
                            list = new List<BindingInfo>();
                            _bindingsBySourceName.Add(key, list);
                        }

                        list.Add(new BindingInfo
                        {
                            TextureId = binding.textureId,
                            SourceTextureName = key,
                            Property = binding.property,
                            MaterialName = NormalizeMaterialName(materialRecord.materialName),
                            ShaderName = Normalize(materialRecord.shaderName),
                            Semantic = Normalize(binding.semantic).ToLowerInvariant(),
                            OriginalWidth = textureRecord.width,
                            OriginalHeight = textureRecord.height
                        });
                    }
                }
            }
        }

        private int LoadReplacementTextures()
        {
            int loaded = 0;

            foreach (KeyValuePair<string, TextureRecord> pair in _textureRecords)
            {
                string id = pair.Key;
                TextureRecord record = pair.Value;

                if (!TryGetReplacementPath(id, out string path))
                {
                    _log.LogWarning("Texture ID non valido: " + id);
                    continue;
                }

                if (!File.Exists(path))
                    continue;

                try
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    if (bytes == null || bytes.Length == 0)
                    {
                        _log.LogWarning("File sostitutivo vuoto: " + path);
                        continue;
                    }

                    bool linear = ShouldLoadAsLinear(id);
                    Texture2D texture = new Texture2D(
                        2,
                        2,
                        TextureFormat.RGBA32,
                        record.mipmap,
                        linear);

                    texture.name = "TextureReplacement_" + id;

                    bool success = LoadPngImage(texture, bytes, false);
                    if (!success)
                    {
                        UnityEngine.Object.Destroy(texture);
                        _log.LogWarning("PNG non leggibile: " + path);
                        continue;
                    }

                    ApplyTextureSettings(texture, record);
                    texture.hideFlags = HideFlags.DontUnloadUnusedAsset;

                    _replacementTextures.Add(id, texture);
                    loaded++;

                    _log.LogInfo(
                        "Sostituzione caricata: " + id + " (" +
                        texture.width + "x" + texture.height + ", linear=" +
                        linear.ToString().ToLowerInvariant() + ").");
                }
                catch (Exception ex)
                {
                    _log.LogWarning(
                        "Caricamento sostituzione fallito per " + id + ": " + ex.Message);
                }
            }

            return loaded;
        }

        private bool TryGetReplacementPath(string textureId, out string path)
        {
            path = null;

            if (string.IsNullOrWhiteSpace(textureId) ||
                textureId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                string.Equals(textureId, ".", StringComparison.Ordinal) ||
                string.Equals(textureId, "..", StringComparison.Ordinal) ||
                textureId.IndexOf('/') >= 0 || textureId.IndexOf('\\') >= 0)
                return false;

            path = Path.GetFullPath(Path.Combine(_replacementRoot, textureId + ".png"));
            string replacementRoot = Path.GetFullPath(_replacementRoot);
            if (!replacementRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                replacementRoot += Path.DirectorySeparatorChar;

            return path.StartsWith(replacementRoot, StringComparison.OrdinalIgnoreCase);
        }


        private static bool LoadPngImage(
            Texture2D texture,
            byte[] imageBytes,
            bool markNonReadable)
        {
            if (!_loadImageMethodResolved)
            {
                _loadImageMethodResolved = true;
                ResolveLoadImageInvoker();
            }

            if (_loadImageInvoker == null)
            {
                throw new MissingMethodException(
                    "Impossibile individuare una firma supportata di " +
                    "UnityEngine.ImageConversion.LoadImage. " +
                    "Verificare UnityEngine.ImageConversionModule.dll e la versione Unity.");
            }

            return _loadImageInvoker(texture, imageBytes, markNonReadable);
        }

        private static void ResolveLoadImageInvoker()
        {
            Type imageConversionType = Type.GetType(
                "UnityEngine.ImageConversion, UnityEngine.ImageConversionModule",
                false);

            if (imageConversionType == null)
            {
                // Prima cerca tra gli assembly già caricati da Unity.
                Assembly[] loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
                foreach (Assembly assembly in loadedAssemblies)
                {
                    if (assembly == null ||
                        !string.Equals(
                            assembly.GetName().Name,
                            "UnityEngine.ImageConversionModule",
                            StringComparison.Ordinal))
                        continue;

                    imageConversionType = assembly.GetType(
                        "UnityEngine.ImageConversion", false);
                    if (imageConversionType != null)
                        break;
                }
            }

            if (imageConversionType == null)
            {
                try
                {
                    Assembly assembly = Assembly.Load(
                        "UnityEngine.ImageConversionModule");
                    imageConversionType = assembly.GetType(
                        "UnityEngine.ImageConversion", false);
                }
                catch
                {
                    // L'errore dettagliato viene registrato da LoadPngImage.
                }
            }

            if (imageConversionType == null)
                return;

            MethodInfo[] methods = imageConversionType.GetMethods(
                BindingFlags.Public | BindingFlags.Static);

            foreach (MethodInfo method in methods)
            {
                if (!string.Equals(method.Name, "LoadImage", StringComparison.Ordinal) ||
                    method.ReturnType != typeof(bool))
                    continue;

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 3 ||
                    parameters[0].ParameterType != typeof(Texture2D) ||
                    parameters[2].ParameterType != typeof(bool))
                    continue;

                Type dataType = parameters[1].ParameterType;

                // Firma legacy: LoadImage(Texture2D, byte[], bool).
                if (dataType == typeof(byte[]))
                {
                    try
                    {
                        _loadImageInvoker = (LoadImageInvoker)Delegate.CreateDelegate(
                            typeof(LoadImageInvoker), method);
                        return;
                    }
                    catch
                    {
                        _loadImageInvoker = null;
                    }
                }

                // Unity 6 può esporre: LoadImage(Texture2D, ReadOnlySpan<byte>, bool).
                // ReadOnlySpan è un ref struct e non può essere passato a MethodInfo.Invoke.
                // Creiamo quindi un bridge IL che costruisce lo span da byte[] e chiama il metodo.
                if (dataType.IsGenericType &&
                    string.Equals(
                        dataType.GetGenericTypeDefinition().FullName,
                        "System.ReadOnlySpan`1",
                        StringComparison.Ordinal) &&
                    dataType.GetGenericArguments()[0] == typeof(byte))
                {
                    ConstructorInfo spanConstructor = dataType.GetConstructor(
                        new Type[] { typeof(byte[]) });

                    if (spanConstructor == null)
                        continue;

                    try
                    {
                        DynamicMethod bridge = new DynamicMethod(
                            "TextureReplacement_LoadImageBridge",
                            typeof(bool),
                            new Type[] { typeof(Texture2D), typeof(byte[]), typeof(bool) },
                            typeof(ReplacementService).Module,
                            true);

                        ILGenerator il = bridge.GetILGenerator();
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Newobj, spanConstructor);
                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Call, method);
                        il.Emit(OpCodes.Ret);

                        _loadImageInvoker = (LoadImageInvoker)bridge.CreateDelegate(
                            typeof(LoadImageInvoker));
                        return;
                    }
                    catch (Exception ex)
                    {
                        _loadImageInvoker = null;
                        // Prova eventuali ulteriori overload compatibili.
                        if (Plugin.Log != null)
                        {
                            Plugin.Log.LogWarning(
                                "Creazione bridge ReadOnlySpan<byte> fallita: " + ex.Message);
                        }
                    }
                }
            }
        }

        private bool ShouldLoadAsLinear(string textureId)
        {
            bool hasDataSemantic = false;
            bool hasColorSemantic = false;

            foreach (KeyValuePair<string, List<BindingInfo>> pair in _bindingsBySourceName)
            {
                foreach (BindingInfo binding in pair.Value)
                {
                    if (!string.Equals(binding.TextureId, textureId, StringComparison.Ordinal))
                        continue;

                    string semantic = binding.Semantic;
                    if (semantic == "normal" || semantic == "metallic" || semantic == "occlusion")
                        hasDataSemantic = true;
                    else
                        hasColorSemantic = true;
                }
            }

            // Il manifest non registra in modo affidabile lo spazio colore originale.
            // In caso di usi misti si preferisce sRGB, evitando una conversione lineare
            // potenzialmente errata per texture diffuse/emission.
            return hasDataSemantic && !hasColorSemantic;
        }

        private static void ApplyTextureSettings(Texture2D texture, TextureRecord record)
        {
            FilterMode filter;
            if (!string.IsNullOrEmpty(record.filterMode) &&
                Enum.TryParse<FilterMode>(record.filterMode, true, out filter))
            {
                texture.filterMode = filter;
            }

            TextureWrapMode wrap;
            if (!string.IsNullOrEmpty(record.wrapMode) &&
                Enum.TryParse<TextureWrapMode>(record.wrapMode, true, out wrap))
            {
                texture.wrapMode = wrap;
            }
        }

        internal void ScanLoadedRenderers()
        {
            if (!_initialized || _replacementTextures.Count == 0)
                return;

            // Unity 6: include anche i Renderer su GameObject inattivi,
            // non restituisce prefab/asset e non ordina l'array (meno lavoro).
            Renderer[] renderers = UnityEngine.Object.FindObjectsByType<Renderer>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);

            int newlyApplied = 0;
            int rendererCount = 0;

            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || renderer.gameObject == null)
                    continue;

                rendererCount++;
                newlyApplied += ScanRenderer(renderer);
            }

            _scanCount++;

            if (newlyApplied > 0)
            {
                _log.LogInfo(
                    "Scansione " + _scanCount + ": applicate " + newlyApplied +
                    " nuove sostituzioni su " + rendererCount + " Renderer caricati.");
            }
            else if (_scanCount == 1)
            {
                _log.LogInfo(
                    "Prima scansione completata: " + rendererCount +
                    " Renderer caricati, nessuna sostituzione applicabile in questa fase.");
            }
        }

        private int ScanRenderer(Renderer renderer)
        {
            int applied = 0;
            Material[] materials;

            try
            {
                materials = renderer.sharedMaterials;
            }
            catch
            {
                return 0;
            }

            if (materials == null)
                return 0;

            foreach (Material material in materials)
            {
                if (material == null)
                    continue;

                string[] properties = GetTextureProperties(material);
                foreach (string property in properties)
                {
                    if (string.IsNullOrEmpty(property) || !material.HasProperty(property))
                        continue;

                    Texture current;
                    try
                    {
                        current = material.GetTexture(property);
                    }
                    catch
                    {
                        continue;
                    }

                    if (current == null)
                        continue;

                    Texture2D replacement = ResolveReplacement(
                        current,
                        material,
                        property);

                    if (replacement == null || current == replacement)
                        continue;

                    string appliedKey = material.GetInstanceID().ToString() + "|" + property;

                    try
                    {
                        material.SetTexture(property, replacement);

                        if (!_appliedBindings.ContainsKey(appliedKey))
                        {
                            _appliedBindings.Add(appliedKey, new AppliedBinding
                            {
                                Material = material,
                                Property = property,
                                OriginalTexture = current,
                                ReplacementTexture = replacement
                            });
                        }

                        applied++;

                        if (_logEachReplacement)
                        {
                            _log.LogInfo(
                                "Texture sostituita: " + current.name +
                                " -> " + replacement.name +
                                " | materiale=" + material.name +
                                " | proprietà=" + property);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(
                            "Impossibile impostare " + property +
                            " sul materiale " + material.name + ": " + ex.Message);
                    }
                }
            }

            return applied;
        }

        private Texture2D ResolveReplacement(
            Texture current,
            Material material,
            string property)
        {
            string sourceName = NormalizeTextureName(current.name);
            if (string.IsNullOrEmpty(sourceName))
                return null;

            List<BindingInfo> candidates;
            if (!_bindingsBySourceName.TryGetValue(sourceName, out candidates))
                return null;

            Dictionary<string, int> scores = new Dictionary<string, int>(StringComparer.Ordinal);
            HashSet<string> availableIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (BindingInfo candidate in candidates)
            {
                if (!_replacementTextures.ContainsKey(candidate.TextureId))
                    continue;

                availableIds.Add(candidate.TextureId);
            }

            if (availableIds.Count == 0)
                return null;

            // Se il nome della texture identifica un solo ID nel manifest,
            // la sostituzione è globale e non richiede altri discriminanti.
            if (availableIds.Count == 1)
            {
                foreach (string id in availableIds)
                    return _replacementTextures[id];
            }

            string materialName = NormalizeMaterialName(material.name);
            string shaderName = material.shader != null
                ? Normalize(material.shader.name)
                : string.Empty;

            foreach (BindingInfo candidate in candidates)
            {
                if (!availableIds.Contains(candidate.TextureId))
                    continue;

                int score = 0;

                if (string.Equals(candidate.Property, property, StringComparison.Ordinal))
                    score += 50;

                if (!string.IsNullOrEmpty(candidate.MaterialName) &&
                    string.Equals(candidate.MaterialName, materialName, StringComparison.OrdinalIgnoreCase))
                    score += 30;

                if (!string.IsNullOrEmpty(candidate.ShaderName) &&
                    string.Equals(candidate.ShaderName, shaderName, StringComparison.OrdinalIgnoreCase))
                    score += 20;

                if (candidate.OriginalWidth == current.width &&
                    candidate.OriginalHeight == current.height)
                    score += 15;

                int oldScore;
                if (!scores.TryGetValue(candidate.TextureId, out oldScore) || score > oldScore)
                    scores[candidate.TextureId] = score;
            }

            int bestScore = -1;
            string bestId = null;
            bool tied = false;

            foreach (KeyValuePair<string, int> pair in scores)
            {
                if (pair.Value > bestScore)
                {
                    bestScore = pair.Value;
                    bestId = pair.Key;
                    tied = false;
                }
                else if (pair.Value == bestScore)
                {
                    tied = true;
                }
            }

            // Con più texture con lo stesso nome, applicare solo se i metadati
            // identificano un candidato sufficientemente preciso e non ambiguo.
            if (bestScore >= 65 && !tied && bestId != null)
                return _replacementTextures[bestId];

            string warningKey = sourceName + "|" + property;
            if (_ambiguityWarnings.Add(warningKey))
            {
                _log.LogWarning(
                    "Sostituzione saltata per nome ambiguo '" + sourceName +
                    "' sulla proprietà " + property +
                    ". Servono metadati più discriminanti; nessun asset è stato modificato.");
            }

            return null;
        }

        private static string[] GetTextureProperties(Material material)
        {
            if (GetTexturePropertyNamesMethod != null)
            {
                try
                {
                    string[] names =
                        GetTexturePropertyNamesMethod.Invoke(material, null) as string[];
                    if (names != null && names.Length > 0)
                        return names;
                }
                catch
                {
                    // Usa l'elenco di compatibilità sottostante.
                }
            }

            return FallbackTextureProperties;
        }

        private static string NormalizeTextureName(string value)
        {
            return Normalize(value);
        }

        private static string NormalizeMaterialName(string value)
        {
            string name = Normalize(value);
            const string instanceSuffix = " (Instance)";

            if (name.EndsWith(instanceSuffix, StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - instanceSuffix.Length).TrimEnd();

            return name;
        }

        private static string Normalize(string value)
        {
            return string.IsNullOrEmpty(value) ? string.Empty : value.Trim();
        }

        public void Dispose()
        {
            // Ripristina soltanto le proprietà che puntano ancora alla nostra
            // texture sostitutiva; evita di sovrascrivere cambiamenti di altri mod.
            foreach (AppliedBinding applied in _appliedBindings.Values)
            {
                if (applied.Material == null || applied.ReplacementTexture == null)
                    continue;

                try
                {
                    if (applied.Material.GetTexture(applied.Property) == applied.ReplacementTexture)
                        applied.Material.SetTexture(applied.Property, applied.OriginalTexture);
                }
                catch
                {
                    // Materiale già distrutto o non più disponibile.
                }
            }

            foreach (Texture2D texture in _replacementTextures.Values)
            {
                if (texture != null)
                    UnityEngine.Object.Destroy(texture);
            }

            _appliedBindings.Clear();
            _replacementTextures.Clear();
            _initialized = false;
        }
    }
}
