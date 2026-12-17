// Copyright (c) 2026 Arthur Aillet, Yize Wu
// SPDX-License-Identifier: MIT

#ifndef GSPLAT_SPARK_INCLUDED
#define GSPLAT_SPARK_INCLUDED

#include "Gsplat.hlsl"
#include "GsplatSkinning.hlsl"
#if defined(GSPLAT_STREAMED_BUFFER)
// Streamed pages bind centers and core attributes as separate fixed-layout planes.
#elif defined(GSPLAT_VERTEX_TEXTURES)
Texture2D<float4> _PackedSplatsTexture;
int _PackedSplatsTextureWidth;

uint LoadPackedSplatWord(uint index)
{
    float4 encoded = _PackedSplatsTexture.Load(
        int3(GsplatLinearTextureCoord(index, _PackedSplatsTextureWidth), 0));
    return GsplatDecodeTextureUInt(encoded);
}

uint4 LoadPackedSplat(uint id)
{
    uint index = id * 4u;
    return uint4(
        LoadPackedSplatWord(index),
        LoadPackedSplatWord(index + 1u),
        LoadPackedSplatWord(index + 2u),
        LoadPackedSplatWord(index + 3u));
}
#else
StructuredBuffer<uint4> _PackedSplatsBuffer;

uint4 LoadPackedSplat(uint id)
{
    return _PackedSplatsBuffer[id];
}
#endif

// Implementation taken from spark.js
// Decode a 24‐bit encoded uint into a quaternion (float4) using the folded octahedral inverse.
float4 DecodeQuatOctXyz88R8(uint encoded)
{
    // Extract the fields.
    uint quantU = encoded & 0xFFU; // bits 0–7
    uint quantV = (encoded >> 8u) & 0xFFU; // bits 8–15
    uint angleInt = encoded >> 16u; // bits 16–23

    // Recover u and v in [0,1], then map to [-1,1].
    float u_f = float(quantU) / 255.0;
    float v_f = float(quantV) / 255.0;
    float2 f = float2(u_f * 2.0 - 1.0, v_f * 2.0 - 1.0);

    float3 axis = float3(f.xy, 1.0 - abs(f.x) - abs(f.y));
    float t = max(-axis.z, 0.0);
    axis.x += (axis.x >= 0.0) ? -t : t;
    axis.y += (axis.y >= 0.0) ? -t : t;
    axis = normalize(axis);

    // Decode the angle θ ∈ [0,π].
    float theta = (float(angleInt) / 255.0) * UNITY_PI;
    float halfTheta = theta * 0.5;
    float s = sin(halfTheta);
    float w = cos(halfTheta);

    return float4(axis * s, w);
}

#define LN_SCALE_MIN -12.0
#define LN_SCALE_MAX 9.0

void UnpackSplat(uint4 packedData, out float4 color, out float3 modelCenter, out float3 scale, out float4 quat)
{
    uint word0 = packedData.x;
    uint word1 = packedData.y;
    uint word2 = packedData.z;
    uint word3 = packedData.w;

    uint4 uColor = uint4(word0 & 0xFFU, (word0 >> 8u) & 0xFFU, (word0 >> 16u) & 0xFFU, (word0 >> 24u) & 0xFFU);
    color = (float4(uColor) / 255.0);

    modelCenter = float3(f16tof32(word1 & 0xFFFFU), f16tof32((word1 >> 16u) & 0xFFFFU), f16tof32(word2 & 0xFFFFU));

    uint3 uScale = uint3(word3 & 0xFFU, (word3 >> 8u) & 0xFFU, (word3 >> 16u) & 0xFFU);
    float lnScaleScale = (LN_SCALE_MAX - LN_SCALE_MIN) / 254.0;
    scale = float3(
        (uScale.x == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.x - 1u) * lnScaleScale),
        (uScale.y == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.y - 1u) * lnScaleScale),
        (uScale.z == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.z - 1u) * lnScaleScale)
    );

    uint uQuat = ((word2 >> 16u) & 0xFFFFU) | ((word3 >> 8u) & 0xFF0000U);
    quat = DecodeQuatOctXyz88R8(uQuat);
}

#ifdef GSPLAT_STREAMED_BUFFER
// The order buffer addresses physical point slots in both planes. Positions stay float32
// because half coordinates can move distant splats enough to change depth order and projection.
// Keep the 12-byte core ABI in sync with SogStreamRawPagePacker in SogStreamPageCodec.cs:
// word 0 = RGBA8 (R in the low byte), word 1 = low 24 bits of octahedral axis/angle,
// word 2 = three low XYZ log-scale bytes. Unused high bytes are not shader flags.
StructuredBuffer<float3> _StreamedCenterBuffer;
StructuredBuffer<uint3> _StreamedCoreBuffer;
#endif

bool InitSplatData(SplatSource source, float4x4 modelView, bool antialiased,
                   out SplatCenter center, out SplatCorner corner, out float4 color,
                   out float3 modelCenter, out float3 modelNormal)
{
    float3 scale;
    float4 rotation;
    #ifdef GSPLAT_STREAMED_BUFFER
    uint3 packed = _StreamedCoreBuffer[source.id];
    uint4 uColor = uint4(packed.x & 0xFFU, (packed.x >> 8u) & 0xFFU,
        (packed.x >> 16u) & 0xFFU, (packed.x >> 24u) & 0xFFU);
    color = float4(uColor) / 255.0;
    modelCenter = _StreamedCenterBuffer[source.id];
    uint3 uScale = uint3(packed.z & 0xFFU, (packed.z >> 8u) & 0xFFU,
        (packed.z >> 16u) & 0xFFU);
    float lnScaleScale = (LN_SCALE_MAX - LN_SCALE_MIN) / 254.0;
    // Zero means a collapsed axis; nonzero bytes span the natural-log interval with 254 steps.
    scale = float3(
        (uScale.x == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.x - 1u) * lnScaleScale),
        (uScale.y == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.y - 1u) * lnScaleScale),
        (uScale.z == 0u) ? 0.0 : exp(LN_SCALE_MIN + float(uScale.z - 1u) * lnScaleScale));
    // The streamed packer encodes a Unity rotation; the decoder returns XYZW but covariance uses WXYZ.
    rotation = DecodeQuatOctXyz88R8(packed.y & 0x00FFFFFFU).wxyz;
    #else
    uint4 packedSplat = LoadPackedSplat(source.id);
    // Keep the existing ordinary Spark unpacking path unchanged.
    UnpackSplat(packedSplat, color, modelCenter, scale, rotation);
    #endif
    SplatCovariance cov = CalcCovariance(rotation, scale);
    modelNormal = GsplatThinAxisNormal(rotation, scale);
    GsplatApplySkinningSurface(source.id, modelCenter, cov, modelNormal);
    if (!InitCenter(modelView, modelCenter, center))
        return false;
    if (!InitCorner(source, cov, center, antialiased, corner))
        return false;
    if (antialiased)
        color.a *= corner.aaFactor;
    return true;
}

#ifndef SH_BANDS_0
#ifdef GSPLAT_VERTEX_TEXTURES
Texture2D<float4> _PackedSH1Texture;
int _PackedSH1TextureWidth;
#if defined(SH_BANDS_2) || defined(SH_BANDS_3) || defined(SH_BANDS_4)
Texture2D<float4> _PackedSH2Texture;
int _PackedSH2TextureWidth;
#endif
#if defined(SH_BANDS_3) || defined(SH_BANDS_4)
Texture2D<float4> _PackedSH3Texture;
int _PackedSH3TextureWidth;
#endif
#ifdef SH_BANDS_4
Texture2D<float4> _PackedSH4Texture;
int _PackedSH4TextureWidth;
#endif
#else
StructuredBuffer<uint2> _PackedSH1Buffer;
#if defined(SH_BANDS_2) || defined(SH_BANDS_3) || defined(SH_BANDS_4)
StructuredBuffer<uint4> _PackedSH2Buffer;
#endif
#if defined(SH_BANDS_3) || defined(SH_BANDS_4)
StructuredBuffer<uint4> _PackedSH3Buffer;
#endif
#ifdef SH_BANDS_4
StructuredBuffer<uint4> _PackedSH4Buffer;
#endif
#endif

void InitSH(uint id, int degree, out float3 sh[SH_COEFFS])
{
    // The variant describes storage. Stop before loading the first unused band.
    [unroll] for (int i = 3; i < SH_COEFFS; ++i) sh[i] = 0;
    #ifdef GSPLAT_VERTEX_TEXTURES
    uint sh1Index = id * 2u;
    uint2 packedSH1 = uint2(
        GsplatDecodeTextureUInt(_PackedSH1Texture.Load(
            int3(GsplatLinearTextureCoord(sh1Index, _PackedSH1TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH1Texture.Load(
            int3(GsplatLinearTextureCoord(sh1Index + 1u, _PackedSH1TextureWidth), 0))));
    #else
    uint2 packedSH1 = _PackedSH1Buffer[id];
    #endif

    // Extract sint7 values packed into 2 x uint32
    sh[0] = float3(
        int(packedSH1.x << 25u) >> 25,
        int(packedSH1.x << 18u) >> 25,
        int(packedSH1.x << 11u) >> 25
    ) / 63.0;
    sh[1] = float3(
        int(packedSH1.x << 4u) >> 25,
        int((packedSH1.x >> 3u) | (packedSH1.y << 29u)) >> 25,
        int(packedSH1.y << 22u) >> 25
    ) / 63.0;
    sh[2] = float3(
        int(packedSH1.y << 15u) >> 25,
        int(packedSH1.y << 8u) >> 25,
        int(packedSH1.y << 1u) >> 25
    ) / 63.0;
    #if defined(SH_BANDS_2) || defined(SH_BANDS_3) || defined(SH_BANDS_4)
    if (degree < 2) return;
    #ifdef GSPLAT_VERTEX_TEXTURES
    uint sh2Index = id * 4u;
    uint4 packedSH2 = uint4(
        GsplatDecodeTextureUInt(_PackedSH2Texture.Load(int3(GsplatLinearTextureCoord(sh2Index, _PackedSH2TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH2Texture.Load(int3(GsplatLinearTextureCoord(sh2Index + 1u, _PackedSH2TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH2Texture.Load(int3(GsplatLinearTextureCoord(sh2Index + 2u, _PackedSH2TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH2Texture.Load(int3(GsplatLinearTextureCoord(sh2Index + 3u, _PackedSH2TextureWidth), 0))));
    #else
    uint4 packedSH2 = _PackedSH2Buffer[id];
    #endif
    // Extract sint8 values packed into 4 x uint32
    sh[3] = float3(
        int(packedSH2.x << 24u) >> 24,
        int(packedSH2.x << 16u) >> 24,
        int(packedSH2.x << 8u) >> 24
    ) / 127.0;
    sh[4] = float3(
        int(packedSH2.x) >> 24u,
        int(packedSH2.y << 24u) >> 24,
        int(packedSH2.y << 16u) >> 24
    ) / 127.0;
    sh[5] = float3(
        int(packedSH2.y << 8u) >> 24,
        int(packedSH2.y) >> 24,
        int(packedSH2.z << 24u) >> 24
    ) / 127.0;
    sh[6] = float3(
        int(packedSH2.z << 16u) >> 24,
        int(packedSH2.z << 8u) >> 24,
        int(packedSH2.z) >> 24
    ) / 127.0;
    sh[7] = float3(
        int(packedSH2.w << 24u) >> 24,
        int(packedSH2.w << 16u) >> 24,
        int(packedSH2.w << 8u) >> 24
    ) / 127.0;
    #endif
    #if defined(SH_BANDS_3) || defined(SH_BANDS_4)
    if (degree < 3) return;
    #ifdef GSPLAT_VERTEX_TEXTURES
    uint sh3Index = id * 4u;
    uint4 packedSH3 = uint4(
        GsplatDecodeTextureUInt(_PackedSH3Texture.Load(int3(GsplatLinearTextureCoord(sh3Index, _PackedSH3TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH3Texture.Load(int3(GsplatLinearTextureCoord(sh3Index + 1u, _PackedSH3TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH3Texture.Load(int3(GsplatLinearTextureCoord(sh3Index + 2u, _PackedSH3TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH3Texture.Load(int3(GsplatLinearTextureCoord(sh3Index + 3u, _PackedSH3TextureWidth), 0))));
    #else
    uint4 packedSH3 = _PackedSH3Buffer[id];
    #endif
    // Extract sint6 values packed into 4 x uint32
    sh[8] = float3(
        int(packedSH3.x << 26u) >> 26,
        int(packedSH3.x << 20u) >> 26,
        int(packedSH3.x << 14u) >> 26
    ) / 31.0;
    sh[9] = float3(
        int(packedSH3.x << 8u) >> 26,
        int(packedSH3.x << 2u) >> 26,
        int((packedSH3.x >> 4u) | (packedSH3.y << 28)) >> 26
    ) / 31.0;
    sh[10] = float3(
        int(packedSH3.y << 22u) >> 26,
        int(packedSH3.y << 16u) >> 26,
        int(packedSH3.y << 10u) >> 26
    ) / 31.0;
    sh[11] = float3(
        int(packedSH3.y << 4u) >> 26,
        int((packedSH3.y >> 2u) | (packedSH3.z << 30u)) >> 26,
        int(packedSH3.z << 24u) >> 26
    ) / 31.0;
    sh[12] = float3(
        int(packedSH3.z << 18u) >> 26,
        int(packedSH3.z << 12u) >> 26,
        int(packedSH3.z << 6u) >> 26
    ) / 31.0;
    sh[13] = float3(
        int(packedSH3.z) >> 26,
        int(packedSH3.w << 26u) >> 26,
        int(packedSH3.w << 20u) >> 26
    ) / 31.0;
    sh[14] = float3(
        int(packedSH3.w << 14u) >> 26,
        int(packedSH3.w << 8u) >> 26,
        int(packedSH3.w << 2u) >> 26
    ) / 31.0;
    #endif
    #ifdef SH_BANDS_4
    if (degree < 4) return;
    #ifdef GSPLAT_VERTEX_TEXTURES
    uint sh4Index = id * 4u;
    uint4 packedSH4 = uint4(
        GsplatDecodeTextureUInt(_PackedSH4Texture.Load(int3(GsplatLinearTextureCoord(sh4Index, _PackedSH4TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH4Texture.Load(int3(GsplatLinearTextureCoord(sh4Index + 1u, _PackedSH4TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH4Texture.Load(int3(GsplatLinearTextureCoord(sh4Index + 2u, _PackedSH4TextureWidth), 0))),
        GsplatDecodeTextureUInt(_PackedSH4Texture.Load(int3(GsplatLinearTextureCoord(sh4Index + 3u, _PackedSH4TextureWidth), 0))));
    #else
    uint4 packedSH4 = _PackedSH4Buffer[id];
    #endif
    // Extract sint4 values packed into 4 x uint32 (8 values per word; 5 unused tail slots).
    // value i (i in [0..26]) lives in word i/8 at bit offset (i%8)*4.
    // sh[15] = values 0,1,2 → word 0 bits 0,4,8
    sh[15] = float3(
        int(packedSH4.x << 28u) >> 28,
        int(packedSH4.x << 24u) >> 28,
        int(packedSH4.x << 20u) >> 28
    ) / 7.0;
    // sh[16] = values 3,4,5 → word 0 bits 12,16,20
    sh[16] = float3(
        int(packedSH4.x << 16u) >> 28,
        int(packedSH4.x << 12u) >> 28,
        int(packedSH4.x << 8u) >> 28
    ) / 7.0;
    // sh[17] = values 6,7,8 → word 0 bits 24,28 + word 1 bit 0
    sh[17] = float3(
        int(packedSH4.x << 4u) >> 28,
        int(packedSH4.x) >> 28,
        int(packedSH4.y << 28u) >> 28
    ) / 7.0;
    // sh[18] = values 9,10,11 → word 1 bits 4,8,12
    sh[18] = float3(
        int(packedSH4.y << 24u) >> 28,
        int(packedSH4.y << 20u) >> 28,
        int(packedSH4.y << 16u) >> 28
    ) / 7.0;
    // sh[19] = values 12,13,14 → word 1 bits 16,20,24
    sh[19] = float3(
        int(packedSH4.y << 12u) >> 28,
        int(packedSH4.y << 8u) >> 28,
        int(packedSH4.y << 4u) >> 28
    ) / 7.0;
    // sh[20] = values 15,16,17 → word 1 bit 28 + word 2 bits 0,4
    sh[20] = float3(
        int(packedSH4.y) >> 28,
        int(packedSH4.z << 28u) >> 28,
        int(packedSH4.z << 24u) >> 28
    ) / 7.0;
    // sh[21] = values 18,19,20 → word 2 bits 8,12,16
    sh[21] = float3(
        int(packedSH4.z << 20u) >> 28,
        int(packedSH4.z << 16u) >> 28,
        int(packedSH4.z << 12u) >> 28
    ) / 7.0;
    // sh[22] = values 21,22,23 → word 2 bits 20,24,28
    sh[22] = float3(
        int(packedSH4.z << 8u) >> 28,
        int(packedSH4.z << 4u) >> 28,
        int(packedSH4.z) >> 28
    ) / 7.0;
    // sh[23] = values 24,25,26 → word 3 bits 0,4,8
    sh[23] = float3(
        int(packedSH4.w << 28u) >> 28,
        int(packedSH4.w << 24u) >> 28,
        int(packedSH4.w << 20u) >> 28
    ) / 7.0;
    #endif
}
#endif

#endif
