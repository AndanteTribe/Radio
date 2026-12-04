#if UNITY_6000_6_OR_NEWER
#nullable enable

using Unity.Loading;
using UnityEngine;

namespace Radio.Tests
{
    public sealed class ContentDirectoryAudioHubTestCatalog : ScriptableObject
    {
        public Loadable<AudioClip> Clip = null!;
    }
}

#endif