// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace Gsplat.Editor
{
    /// <summary>
    /// The ordinary GSPLAT_ORDER_BUFFER variant is drawn only by WebGPU players, together with
    /// sampled splat textures (the structured-buffer path already reads _OrderBuffer). Stripping
    /// unused ordinary combinations does not affect the separately gated streamed variants.
    /// </summary>
    sealed class GsplatShaderVariantStripper : IPreprocessShaders
    {
        static readonly ShaderKeyword s_orderBuffer = new(GsplatUtils.k_OrderBufferKeyword);
        static readonly ShaderKeyword s_vertexBuffers = new(GsplatUtils.k_VertexBufferKeyword);
        static readonly ShaderKeyword s_streamedBuffer = new("GSPLAT_STREAMED_BUFFER");
        static readonly ShaderKeyword s_spark = new("SPARK");
        static readonly ShaderKeyword s_shBands4 = new("SH_BANDS_4");

        public int callbackOrder => 0;

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet,
            IList<ShaderCompilerData> data)
        {
            for (int i = data.Count - 1; i >= 0; --i)
            {
                ShaderKeywordSet keywords = data[i].shaderKeywordSet;
                bool orderBuffer = keywords.IsEnabled(s_orderBuffer);
                bool vertexBuffers = keywords.IsEnabled(s_vertexBuffers);
                bool streamedBuffer = keywords.IsEnabled(s_streamedBuffer);
                if (streamedBuffer
                    ? ShouldStripStreamed(shader.name, data[i].shaderCompilerPlatform, keywords.IsEnabled(s_spark),
                        keywords.IsEnabled(s_shBands4), orderBuffer, vertexBuffers)
                    : ShouldStrip(data[i].shaderCompilerPlatform, orderBuffer, vertexBuffers))
                    data.RemoveAt(i);
            }
        }

        // Keep a valid variant even in a build with no streamed component in its scenes: a
        // runtime-created renderer can still open a URL. Only discard combinations the current
        // stream sources/backends cannot use; do not make ordinary stripping depend on them.
        // SH_BANDS_0..4 is one mutually exclusive multi_compile set. The streamed page ABI ends at SH3.
        internal static bool ShouldStripStreamed(string shaderName, ShaderCompilerPlatform platform, bool spark,
            bool sh4, bool orderBuffer, bool vertexBuffers) =>
            shaderName != "Gsplat/Standard" || !spark || sh4 || !orderBuffer || !vertexBuffers ||
            // Match the selected compiler backend, not the editor's active build target. That
            // also keeps the right variant in asset bundles. D3D covers D3D11 and D3D12; browser
            // WebGPU is distinct from the GLES3x compiler used by WebGL 2.
            platform is not (ShaderCompilerPlatform.D3D or ShaderCompilerPlatform.Vulkan or
                ShaderCompilerPlatform.Metal or ShaderCompilerPlatform.WebGPU);

        internal static bool ShouldStrip(ShaderCompilerPlatform platform, bool orderBuffer,
            bool vertexBuffers) =>
            orderBuffer && (platform != ShaderCompilerPlatform.WebGPU || vertexBuffers);
    }
}
