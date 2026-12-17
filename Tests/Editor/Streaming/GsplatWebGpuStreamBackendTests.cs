// SPDX-License-Identifier: MIT

using NUnit.Framework;
using UnityEngine.Rendering;

namespace Gsplat.Tests
{
    internal sealed class GsplatWebGpuStreamBackendTests
    {
        [Test]
        public void WebGpuStreamCapabilityRequiresThreeVertexStorageBindingsAndReadback()
        {
            string Check(GraphicsDeviceType api = GraphicsDeviceType.WebGPU, int bindings = 3,
                bool readback = true, bool instancing = true, int shaderLevel = 45,
                int sh = 0, bool ordered = true, long size = 256L * 1024 * 1024) =>
                GsplatWebGpuStreamBackend.GetUnsupportedReason(api, shaderLevel, bindings,
                    instancing, readback, size, sh, ordered);
            Assert.That(Check(), Is.Null);
            Assert.That(Check(api: GraphicsDeviceType.OpenGLES3), Does.Contain("requires WebGPU"));
            // Ordinary WebGPU order only needs one storage binding. It cannot attest support
            // for both streamed attribute planes, and the capability check cannot inspect fences.
            Assert.That(Check(bindings: 2), Does.Contain("3 vertex-stage storage buffers"));
            Assert.That(Check(bindings: 0), Is.Not.Null);
            Assert.That(Check(readback: false), Does.Contain("asynchronous GPU readback"));
            Assert.That(Check(shaderLevel: 35), Does.Contain("shader model 4.5"));
            Assert.That(Check(instancing: false), Is.Not.Null);
            Assert.That(Check(sh: -1), Does.Contain("degrees 0 through 3"));
            Assert.That(Check(sh: 4), Does.Contain("degrees 0 through 3"));
            Assert.That(Check(ordered: false), Does.Contain("explicit order buffer"));
            Assert.That(Check(size: 0), Does.Contain("size limit"));
        }

        [TestCase(0, 3)]
        [TestCase(1, 4)]
        [TestCase(2, 5)]
        [TestCase(3, 6)]
        public void WebGpuUsesActualSourceDegreeForItsVertexBindingLimit(int degree, int required)
        {
            string Check(int bindings) => GsplatWebGpuStreamBackend.GetUnsupportedReason(GraphicsDeviceType.WebGPU,
                45, bindings, true, true, 128L << 20, degree, true);
            Assert.That(Check(required), Is.Null);
            Assert.That(Check(required - 1), Does.Contain($"SH{degree} needs {required}"));
        }

        [Test]
        public void WebGpuStoragePlaneLimitNeverMeansTotalPoolOrUnknownAllocationLimit()
        {
            Assert.That(GsplatWebGpuStreamBackend.GetStoragePlaneLimit(512L << 20), Is.EqualTo(128L << 20));
            Assert.That(GsplatWebGpuStreamBackend.GetStoragePlaneLimit(64L << 20), Is.EqualTo(64L << 20));
            Assert.That(GsplatWebGpuStreamBackend.GetStoragePlaneLimit(0), Is.Zero);
            Assert.That(GsplatWebGpuStreamBackend.GetStoragePlaneLimit(-1), Is.Zero);
        }

        [Test]
        public void FailedWebGpuRetirementNeverBecomesASuccessfulRelease()
        {
            var proof = new WebGpuStreamReadback();
            Assert.That(proof.Status, Is.EqualTo(WebGpuStreamReadback.State.NotRequested));
            proof.Begin(null);
            Assert.That(proof.Status, Is.EqualTo(WebGpuStreamReadback.State.Failed));
            Assert.That(proof.Failure, Does.Contain("order buffer"));
            proof.Begin(null);
            Assert.That(proof.Status, Is.EqualTo(WebGpuStreamReadback.State.Failed));
        }
    }
}
