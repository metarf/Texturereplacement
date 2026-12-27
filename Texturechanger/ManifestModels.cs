using System;
using System.Collections.Generic;
using Newtonsoft.Json;

// Json.NET popola i campi pubblici tramite reflection.
// Il compilatore C# non vede tali assegnazioni.
#pragma warning disable 0649

namespace TextureReplacement
{
    // DTO compatibili con il manifest prodotto da Texture Capture.
    // I due plugin restano indipendenti.

    [Serializable, JsonObject(MemberSerialization.Fields)]
    internal sealed class CaptureManifest
    {
        public List<TextureRecord> textures = new List<TextureRecord>();
        public List<ObjectRecord> objects = new List<ObjectRecord>();
    }

    [Serializable, JsonObject(MemberSerialization.Fields)]
    internal sealed class TextureRecord
    {
        public string id;
        public string sha256;
        public string file;
        public int width;
        public int height;
        public string unityTextureType;
        public string textureFormat;
        public bool mipmap;
        public string filterMode;
        public string wrapMode;
        public string colorSpaceNote;
        public int referenceCount;
    }

    [Serializable, JsonObject(MemberSerialization.Fields)]
    internal sealed class ObjectRecord
    {
        public string captureId;
        public string capturedAtUtc;
        public string objectName;
        public string hierarchyPath;
        public string rendererType;
        public string meshName;

        public List<MaterialRecord> materials =
            new List<MaterialRecord>();
    }

    [Serializable, JsonObject(MemberSerialization.Fields)]
    internal sealed class MaterialRecord
    {
        public int materialSlot;
        public string materialName;
        public string shaderName;

        public List<TextureBindingRecord> textures =
            new List<TextureBindingRecord>();
    }

    [Serializable, JsonObject(MemberSerialization.Fields)]
    internal sealed class TextureBindingRecord
    {
        public string property;
        public string semantic;
        public string textureId;
        public string sourceTextureName;
        public string scale;
        public string offset;
    }
}

#pragma warning restore 0649