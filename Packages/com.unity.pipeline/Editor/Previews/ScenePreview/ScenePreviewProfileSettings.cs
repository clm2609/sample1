using UnityEngine;

namespace Unity.Pipeline.Editor.Previews
{
    /// <summary>
    /// The Scene Preview settings of one build profile, attached to it as a component (Unity 6000.7 and later).
    /// A build profile that carries them is a preview profile: the archives a preview import builds while it is
    /// active follow them.
    /// </summary>
    public sealed class ScenePreviewProfileSettings : ScriptableObject
    {
        [SerializeField, Min(0)] int m_MaxTextureSize;

        /// <summary>The largest side, in pixels, of a texture in an archive. 0 means no cap.</summary>
        public int MaxTextureSize
        {
            get => Mathf.Max(0, m_MaxTextureSize);
            set => m_MaxTextureSize = Mathf.Max(0, value);
        }
    }
}
