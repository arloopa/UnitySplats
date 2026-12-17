// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using Gsplat.Editor;
using NUnit.Framework;
using UnityEditor.Rendering;
using UnityEngine.Rendering;

namespace Gsplat.Tests
{
    public class GsplatWebGpuOrderPathTests
    {
        [Test]
        public void OrderBufferRequiresWebGpuWithVertexStorageBuffers()
        {
            Assert.IsTrue(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.WebGPU, 8));
            Assert.IsFalse(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.WebGPU, 0),
                "WebGPU devices without vertex storage buffers must keep the order texture.");
            Assert.IsFalse(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.OpenGLES3, 8));
            Assert.IsFalse(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.Vulkan, 8));
        }

        [TestCase(ShaderCompilerPlatform.D3D, false)]
        [TestCase(ShaderCompilerPlatform.Vulkan, false)]
        [TestCase(ShaderCompilerPlatform.WebGPU, false)]
        [TestCase(ShaderCompilerPlatform.Metal, false)]
        [TestCase(ShaderCompilerPlatform.OpenGLCore, true)]
        [TestCase(ShaderCompilerPlatform.GLES3x, true)]
        public void StreamedVariantsKeepOnlySupportedPackedProfiles(ShaderCompilerPlatform platform, bool stripped)
        {
            const string shader = "Gsplat/Standard";
            Assert.That(GsplatShaderVariantStripper.ShouldStripStreamed(shader, platform, true, sh4: false, true, true),
                Is.EqualTo(stripped), "All reachable SH0 through SH3 variants must survive on supported APIs.");
            Assert.That(GsplatShaderVariantStripper.ShouldStripStreamed(shader, platform, true, sh4: true, true, true), Is.True);
            Assert.That(GsplatShaderVariantStripper.ShouldStripStreamed(shader, platform, false, false, true, true), Is.True);
            Assert.That(GsplatShaderVariantStripper.ShouldStripStreamed(shader, platform, true, false, false, true), Is.True);
            Assert.That(GsplatShaderVariantStripper.ShouldStripStreamed(shader, platform, true, false, true, false), Is.True);
        }

        [Test]
        public void NativeAdmissionChecksCapabilitiesOnAnExplicitlySupportedApi()
        {
            string Check(bool compute = true, int level = 45, bool instancing = true, int bindings = 6, long perBuffer = 4096,
                bool fence = true, bool asyncCompute = true, bool readback = false) =>
                GsplatStreamRendererImpl.NativeBackendUnsupportedReason(GraphicsDeviceType.Metal, 3, true,
                    compute, level, instancing, bindings, perBuffer, fence, asyncCompute, readback);

            Assert.That(Check(), Is.Null);
            Assert.That(Check(fence: false, asyncCompute: false, readback: true), Is.Null);
            Assert.That(Check(compute: false), Does.Contain("compute shaders"));
            Assert.That(Check(level: 35), Does.Contain("shader model 4.5"));
            Assert.That(Check(instancing: false), Does.Contain("instancing"));
            Assert.That(Check(bindings: 5), Does.Contain("needs 6"));
            Assert.That(Check(perBuffer: 0), Does.Contain("allocation limit"));
            Assert.That(Check(asyncCompute: false), Does.Contain("retirement"));
            Assert.That(Check(fence: false), Does.Contain("retirement"));
        }

        [TestCase(GraphicsDeviceType.Direct3D11, true)]
        [TestCase(GraphicsDeviceType.Direct3D12, true)]
        [TestCase(GraphicsDeviceType.Vulkan, true)]
        [TestCase(GraphicsDeviceType.Metal, true)]
        [TestCase(GraphicsDeviceType.OpenGLES3, false)]
        [TestCase(GraphicsDeviceType.OpenGLCore, false)]
        [TestCase(GraphicsDeviceType.WebGPU, false)]
        public void NativeAdmissionDoesNotPromoteUnadaptedApis(GraphicsDeviceType device, bool allowed)
        {
            string reason = GsplatStreamRendererImpl.NativeBackendUnsupportedReason(device, 3, true,
                true, 45, true, 6, 4096, true, true, true);
            Assert.That(reason == null, Is.EqualTo(allowed));
        }

        [Test]
        public void OrderBufferVariantsAreKeptOnlyForWebGpuTexturePath()
        {
            Assert.IsFalse(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.WebGPU, orderBuffer: true, vertexBuffers: false));
            Assert.IsTrue(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.WebGPU, orderBuffer: true, vertexBuffers: true));
            Assert.IsTrue(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.Vulkan, orderBuffer: true, vertexBuffers: false));
            Assert.IsTrue(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.Metal, orderBuffer: true, vertexBuffers: true));
            Assert.IsFalse(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.D3D, orderBuffer: false, vertexBuffers: true),
                "Variants without the order-buffer keyword must never be stripped.");
            Assert.IsFalse(GsplatShaderVariantStripper.ShouldStrip(
                ShaderCompilerPlatform.WebGPU, orderBuffer: false, vertexBuffers: false),
                "WebGPU devices without vertex storage buffers need the texture-order variant.");
        }
    }
}
