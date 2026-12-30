// Strand fur: each instance is one strand of 4 points (3 segments) expanded into an 8-vertex camera-facing ribbon.
// Passes: PSSceneLuma reduces the frame to what SceneLit reads, PSSurfaceLight keeps the fur surface's share of it, and
// CSStrandMatrices skins and colours each strand; then, all into a multisampled fur layer, VSUnder/PSUnder draw the fur surface
// (undercoat), VSMain/PSMain the strands with per-sample stochastic coverage; the resolved layer (premultiplied) is blended
// over the frame by VSComposite/PSComposite.
// Matrices are row-major and used as mul(v, M) to match System.Numerics.
#pragma pack_matrix(row_major)

struct SkinData
{
    uint2 bones;     // 8 x u8 bone indices (unused: index 0, weight 0)
    float4 w0, w1;
};

StructuredBuffer<float4> Points : register(t0);       // xyz model/bind space, w radius
StructuredBuffer<SkinData> Skins : register(t1);
StructuredBuffer<float4> Bones : register(t2);        // 4 rows per bone (explicit rows: no matrix-packing ambiguity); from MaxBones on, last frame's
Texture2D<float> SceneDepth : register(t3);
Texture2D<float4> SceneLuma : register(t4);           // per pixel: the frame's linear luminance, the scene's view distance, LightTint
struct MeshVertex
{
    float3 position;
    float3 normal;
};
StructuredBuffer<MeshVertex> MeshVertices : register(t5);
StructuredBuffer<SkinData> MeshSkins : register(t6);
Texture2D<float4> FurLayer : register(t7);            // resolved fur layer, premultiplied by coverage
#ifdef FUR_1X
Texture2D<float> FurDepth : register(t8);             // the fur layer's own depth (MSAA off)
#else
Texture2DMS<float> FurDepth : register(t8);           // the fur layer's own depth
#endif
struct StrandMatrix
{
    float3 r0, r1, r2, r3;  // SkinMatrix rows without w (only mul(float4(p, 1), m).xyz is taken)
    uint3 color;            // SurfaceColor as halves: r | g << 16, b | light gain << 16; then its 'brightest' as a float
    float3 l0, l1, l2, l3;  // the same rows with last frame's bones
};
StructuredBuffer<StrandMatrix> StrandMatrices : register(t9);
RWStructuredBuffer<StrandMatrix> StrandMatricesOut : register(u0);
Texture2D<float4> SurfaceLight : register(t11);       // the back buffer's size rounded down to powers of two (SurfaceLightSize), with mips: the light on the fur surface (luminance x its gain) x coverage, coverage, light x LightTint x coverage
Texture2D<float2> Overlaid : register(t32);           // SurfaceLight's size, with mips: 1 where the item's surface lies under something else (PSOverlaid), 1 / that surface's view depth (m); a mip holds the share and the share x the mean
SamplerState LinearClamp : register(s0);
Texture2D<float4> SceneColor : register(t10);         // copy of the lit frame (display-encoded) taken just before drawing
Texture2D<float4> FurHistory : register(t30);         // PSTemporal's output last frame
#ifdef FUR_1X
Texture2D<float2> Motion : register(t31);             // per fur layer pixel (MSAA off)
#else
Texture2DMS<float2> Motion : register(t31);           // per fur layer sample: where it was on screen last frame, in pixels from now
#endif
Texture2D<float4> SceneAlbedo : register(t29);        // the game's GBuffer 2: rgb = square root of the diffuse colour it lit each pixel with
// Per strand root / undercoat vertex: x = rank of its fur material among the item's | 0x10000 when y holds its UV (u | v << 16,
// halves). Baked assets have no UVs.
StructuredBuffer<uint2> StrandSurfaces : register(t12);
StructuredBuffer<uint2> MeshSurfaces : register(t20);
// The live colour tables of the item's fur materials (dye applied): R16G16B16A16_FLOAT, row r's diffuse at texel (0, r).
Texture2D<float4> ColorTable0 : register(t13);
Texture2D<float4> ColorTable1 : register(t14);
Texture2D<float4> ColorTable2 : register(t15);
Texture2D<float4> ColorTable3 : register(t16);
// Their index maps (which table rows colour each texel) and diffuse maps.
Texture2D<float4> IndexMap0 : register(t21);
Texture2D<float4> IndexMap1 : register(t22);
Texture2D<float4> IndexMap2 : register(t23);
Texture2D<float4> IndexMap3 : register(t24);
Texture2D<float4> DiffuseMap0 : register(t25);
Texture2D<float4> DiffuseMap1 : register(t26);
Texture2D<float4> DiffuseMap2 : register(t27);
Texture2D<float4> DiffuseMap3 : register(t28);
SamplerState LinearWrap : register(s1);
// Culling: CSStrandMatrices lists the baked strands that can show, VSMain draws only those (DrawInstancedIndirect).
StructuredBuffer<uint> VisibleStrands : register(t17);      // front to back, see DepthBuckets
RWStructuredBuffer<uint> VisibleStrandsOut : register(u2);
RWByteAddressBuffer DrawArgs : register(u1);                // DrawInstancedIndirect arguments; this item's InstanceCount at ArgsOffset + 4
// Hi-Z: mip L holds the farthest scene view distance over 2^(L+1) x 2^(L+1) scene depth texels; mip 0 is a power of two at
// least half the depth size, and texels past the depth's edge hold open sky.
Texture2D<float> HiZ : register(t18);
Texture2D<float> HiZSource : register(t19);                 // the mip below the one being built
RWTexture2D<float> HiZDest : register(u3);
// Front-to-back order: CSStrandMatrices keys each visible strand by its depth bucket and its place in it, CSBucketOffsets turns
// the bucket counts into offsets and the instance count, CSScatter writes the visible list in bucket order: nearest first, so
// early-Z rejects more of the strands behind (blending is off and the depth test strict, so only equal-depth ties change).
// Within a bucket the order stays the shuffled asset order: Morton-ordered strands drew 2.8 ms slower (2026-11-08).
static const uint DepthBuckets = 256;
RWStructuredBuffer<uint> StrandKeys : register(u4);         // bucket << 24 | place, or ~0 when not drawn
RWStructuredBuffer<uint> Buckets : register(u5);            // DepthBuckets counts, then DepthBuckets offsets
// Seen-strand feedback (CullFlags & 4): per strand whether it won a fur layer sample last frame or wasn't tested (out of view,
// behind the scene, or past SeenDrawn); this frame's flags for all items at SeenBase + strand (CSStrandMatrices, CSSeen).
// It replaced two passes with a Hi-Z of the fur drawn so far: the same image, 5.6 ms faster at 3 m (2026-11-12).
StructuredBuffer<uint> LastSeen : register(t35);
RWStructuredBuffer<uint> Seen : register(u7);
#ifdef FUR_1X
Texture2D<uint> StrandIds : register(t34);            // SeenBase + strand + 1 of the strand that won the pixel, 0 = none
#else
Texture2DMS<uint> StrandIds : register(t34);                // SeenBase + strand + 1 of the strand that won a sample, 0 = none
#endif

cbuffer Frame : register(b0)
{
    row_major float4x4 ViewProj;
    row_major float4x4 Proj;
    float3 CameraPos;      float MinPixelWidth;     // ribbons never get thinner than this many pixels
    float2 ViewportSize;   float2 DepthUvScale;    // ViewportSize: the part of the target the frame is in; SV_Position.xy * DepthUvScale -> scene depth texel
    float3 LightDir;       float LightIntensity;   // LightDir points from surface towards light
    float3 BaseColor;      float RootDarken;       // fur colour of undyed items; colour at root = colour * RootDarken
    float3 AmbientColor;   float Opacity;
    float LengthScale;     float WidthScale;  float DepthBiasMeters; float Specular;
    float FadeStart;       float OutputGamma; float HueJitter;       uint FrameIndex;
    uint UseSceneDepth;    uint TemporalDither; uint DebugSolid; float Gravity;   // Gravity: droop towards world -Y
    float SurfaceLighting; float SceneLighting; float SceneGain; uint HasSceneColor;   // SurfaceLighting: 0 = pure Kajiya-Kay, 1 = soft lighting from the growth direction; SceneLighting: 0 = synthetic only, 1 = brightness from the game's lit item
    float Exposure;        float AgxToneMap;   uint ChildCount;   float ChildSpread;   // AgxToneMap: 0 = gamma only, 1 = AgX like the reference render; ChildCount strands drawn per baked strand
    float Absorption;      float FacingDepth;  float CoverageScale; uint SampleCount;
    float UndercoatDarken; uint TableMask;     uint DrawnStrands; uint CullFlags;   // TableMask: bit k / 4 + k / 8 + k = ColorTable<k> / IndexMap<k> / DiffuseMap<k> is bound
    uint2 HiZSize;         uint HiZLevels;     uint ArgsOffset;   // CullFlags: 1 = outside the view, 2 = behind the scene (Hi-Z), 4 = seen feedback
    uint RecolorUndyed;    float TemporalBlend; uint HideBuried; float SceneSmoothing;   // RecolorUndyed: items in Hikari's undyed colour take BaseColor; TemporalBlend: PSTemporal's weight of this frame (1 = no history); HideBuried: see VSMain; SceneSmoothing: see SceneLit
    row_major float4x4 LastViewProj;
    uint SeenBase;         uint SeenDrawn;     uint2 SurfaceLightSize;   // seen-strand feedback: see LastSeen; SurfaceLight's size
    float2 SceneJitter;    uint FurStyle;      float WallPileScale;      // SceneJitter: pixels shifted (TAA/upscalers); FurStyle: 0 = Classic, 1 = Wall Fur; WallPileScale: 0.10..0.25 etc.
};

struct VsOut
{
    float4 pos : SV_Position;
    float3 world : WORLDPOS;
    float3 tangent : TANGENT;
    nointerpolation float3 growth : GROWTH;
    float t : INTERCEPT;
    float coverage : COVERAGE;
    nointerpolation uint strand : STRAND;
    nointerpolation float4 surface : SURFACE;   // SurfaceColor of the strand's material
    // Per strand copy: brightness jitter and whether the root is usable for SceneLit; then the scene light there (SceneLit's scale).
    nointerpolation float2 shade : SHADE;
    nointerpolation float3 rootLight : ROOTLIGHT;
    nointerpolation float brightest : BRIGHTEST; // SurfaceColor's
    float4 lastClip : LASTCLIP; // clip position last frame
};

float LinearDepth(float d);
float3 SceneLit(float3 color, float2 at, float depth, float gain, float brightest, float viewDepth);

float4x4 Bone(uint b)
{
    return float4x4(Bones[b * 4], Bones[b * 4 + 1], Bones[b * 4 + 2], Bones[b * 4 + 3]);
}

static const uint MaxBones = 256; // Renderer.MaxBones

// palette: 0 = this frame's bones, MaxBones = last frame's.
float4x4 SkinMatrix(SkinData s, uint palette)
{
    float w[8] = { s.w0.x, s.w0.y, s.w0.z, s.w0.w, s.w1.x, s.w1.y, s.w1.z, s.w1.w };
    float4x4 m = 0;
    [unroll] for (uint k = 0; k < 8; k++)
        m += Bone(palette + ((s.bones[k / 4] >> (k % 4 * 8)) & 0xFF)) * w[k];
    return m;
}

// Where a point was on screen last frame (last: its clip position then), in pixels from where it is now ('at').
float2 MotionOf(float4 last, float2 at)
{
    return last.w > 0 ? (last.xy / last.w * float2(0.5, -0.5) + 0.5) * ViewportSize - at : 1e5; // behind the camera: no history
}

// Row 0 of Hikari's materials, undyed. Such items take the configured fur colour so an outfit matches the coat (unless
// RecolorUndyed is off); dyes and other colours (the white boots, the red boa) show as they are.
static const float3 UndyedFur = float3(0.984, 0.615, 0.603);
static const float3 Luminance = float3(0.2126, 0.7152, 0.0722);
// How far the game's depth may be from a point of the item's surface where the game shows that surface: under 5 mm in game
// (skinning and depth precision). A tail or horns over the coat lie 1.5 cm and more in front of it.
static const float OwnSurface = 0.01;

float3 TableRow(Texture2D<float4> table, uint row)
{
    uint w, h;
    table.GetDimensions(w, h);
    return table.Load(int3(0, min(row, h - 1), 0)).rgb; // Dawntrail tables have 32 rows, older ones 16
}

// See SurfaceColor. 'mask' bits: 1 = the table is bound, 16 = the index map, 256 = the diffuse map.
float4 MaterialColor(Texture2D<float4> table, Texture2D<float4> index, Texture2D<float4> diffuse, uint mask, bool mapped, float2 uv, float2 dx, float2 dy,
                     bool even, out float brightest, out float3 albedo)
{
    // As the game's character shaders: the index map's red picks a pair of table rows and its green blends them (row 0 without
    // one; every installed fur material's fur_id selects row 0 on all texels), times the diffuse map squared.
    float3 row = UndyedFur;
    if (mask & 1)
    {
        uint pair = 0;
        float blend = 0;
        if (mapped && (mask & 16))
        {
            uint w, h;
            index.GetDimensions(w, h);
            float2 id = index.Load(int3(frac(uv) * float2(w, h), 0)).rg;
            pair = (uint)round(id.r * 255.0 / 17.0);
            blend = 1.0 - id.g;
        }
        row = lerp(TableRow(table, pair * 2), TableRow(table, pair * 2 + 1), blend);
    }
    float3 tint = 1;
    albedo = mask & 1 ? row : 0; // as GBuffer 2 holds it (squared): the table row times the diffuse map squared; 0 = unknown
    if (mapped && (mask & 256))
    {
        uint w, h, levels;
        diffuse.GetDimensions(0, w, h, levels);
        float3 d;
        // 'even': no finer than the map's 512-texel level. Fur maps are per-texel noise for the game's flat mesh (Hikari's
        // fur_diff: luminance 0.53-0.98 per texel at 4096, 0.76-0.82 at 512; its Darker variant 0.25-1). One texel per strand
        // made that noise each strand's colour, and Depth colour and Partings raise the colour to a power: dark specks wherever
        // the view looks into the fur (Hikari's report on 0.6.1). Patterns larger than that level stay.
        if (even)
        {
            float2 size = float2(w, h);
            float lod = log2(max(max(length(dx * size), length(dy * size)), 1e-6));
            d = diffuse.SampleLevel(LinearWrap, uv, max(lod, max((float)firstbithigh(max(w, h)) - 9, 0))).rgb;
        }
        else
            d = diffuse.SampleGrad(LinearWrap, uv, dx, dy).rgb;
        // The map's mean from its 4x4 mip, all 16 texels in 4 bilinear taps: the 1x1 mip of some maps is black (a 4096x4096
        // fur map's, with its 2x2 to 16x16 mips intact), which made the tint over 100x too bright.
        int level = min(max((int)firstbithigh(min(w, h)) - 2, 0), (int)levels - 1);
        float3 mean = 0;
        [unroll] for (uint k = 0; k < 4; k++)
            mean += diffuse.SampleLevel(LinearWrap, float2(k & 1 ? 0.75 : 0.25, k & 2 ? 0.75 : 0.25), level).rgb / 4;
        // Over the map's mean, so it varies the colour without changing its average.
        tint = d * d / max(dot(mean * mean, Luminance), 1e-3);
        albedo *= d * d;
    }
    float3 game = row * tint; // what the game draws there
    brightest = mask & 1 ? dot(row, Luminance) : 1e9; // without the table the game's colour is unknown
    bool undyed = !(mask & 1) || distance(row, UndyedFur) <= 0.02;
    float3 color = undyed && RecolorUndyed != 0 ? BaseColor : row;
    return float4(color * tint, min(dot(UndyedFur, Luminance) / max(dot(game, Luminance), 1e-3), 16.0));
}

// Fur colour (rgb) at a point of the item's surface: its fur material ('material', as StrandSurfaces.x) at 'uv', read live so
// dyes and colour-table edits show the next frame. And its scene light gain (a): SceneLit reads the light off the game's own
// lit item, dye and texture included, so without the gain a dark dye darkens the fur twice, as its colour and again as less
// light. It also takes the texture's brightness back out: SceneLit's taps already hold it, averaged, and twice would square
// its contrast. Capped because a near-black item's pixels are mostly sheen, which no dye darkens. dx, dy: uv's screen
// derivatives (0 = the finest mip). 'even': the fur's colour, without the map's fine noise (MaterialColor); not for dividing
// the game's own pixels by. 'brightest': the luminance of its colour table row, which its diffuse colour in GBuffer 2
// never exceeds (the diffuse map is at most 1), so SceneLit can leave out other surfaces.
float4 SurfaceColor(uint material, float2 uv, float2 dx, float2 dy, bool even, out float brightest, out float3 albedo)
{
    bool mapped = (material & 0x10000) != 0;
    material = min(material & 0xFFFF, 3u); // an item's fifth fur material and up share the fourth's textures
    uint mask = TableMask >> material;
    float4 result = 0;
    switch (material)
    {
        case 0: result = MaterialColor(ColorTable0, IndexMap0, DiffuseMap0, mask, mapped, uv, dx, dy, even, brightest, albedo); break;
        case 1: result = MaterialColor(ColorTable1, IndexMap1, DiffuseMap1, mask, mapped, uv, dx, dy, even, brightest, albedo); break;
        case 2: result = MaterialColor(ColorTable2, IndexMap2, DiffuseMap2, mask, mapped, uv, dx, dy, even, brightest, albedo); break;
        default: result = MaterialColor(ColorTable3, IndexMap3, DiffuseMap3, mask, mapped, uv, dx, dy, even, brightest, albedo); break;
    }
    return result;
}

float4 SurfaceColor(uint material, float2 uv, float2 dx, float2 dy, bool even, out float brightest)
{
    float3 albedo;
    return SurfaceColor(material, uv, dx, dy, even, brightest, albedo);
}

float2 UnpackUv(uint packed)
{
    return float2(f16tof32(packed), f16tof32(packed >> 16));
}

uint HashU(uint3 v)
{
    v = v * 1664525u + 1013904223u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    v ^= v >> 16u;
    v.x += v.y * v.z; v.y += v.z * v.x; v.z += v.x * v.y;
    return v.x;
}

float Hash(uint3 v)
{
    return (HashU(v) & 0x00FFFFFF) / 16777216.0;
}

float3 PointWorld(uint strand, uint i, float4x4 m, float3 rootModel, float3 rootWorld, float lengthFactor)
{
    float3 p = rootModel + (Points[strand * 4 + i].xyz - Points[strand * 4].xyz) * LengthScale * lengthFactor;
    // Bend towards the ground more along the strand while keeping each point's distance from the root.
    float3 v = mul(float4(p, 1), m).xyz - rootWorld;
    float d = length(v);
    if (d < 1e-6) return rootWorld;
    v.y -= Gravity * d * (i / 3.0) * 2.0;
    float vLen = length(v);
    return rootWorld + (vLen > 1e-6 ? v / vLen : float3(0, -1, 0)) * d;
}

VsOut VSMain(uint vid : SV_VertexID, uint instance : SV_InstanceID)
{
    uint i = vid >> 1;
    float side = (vid & 1) ? 1.0 : -1.0;
    // The asset is baked at a tenth of the reference's interpolated-child density; extra children copy their parent's shape
    // from a root moved randomly across the surface (perpendicular to the parent), with some length variation.
    uint strand = VisibleStrands[instance / ChildCount], child = instance % ChildCount;
    float3 rootModel = Points[strand * 4].xyz;
    float lengthFactor = 1.0;
    if (child > 0)
    {
        float3 g = normalize(Points[strand * 4 + 3].xyz - rootModel);
        float3 a = normalize(cross(g, abs(g.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0)));
        float angle = 6.2831853 * Hash(uint3(strand, child, 11u));
        rootModel += (a * cos(angle) + cross(g, a) * sin(angle)) * ChildSpread * sqrt(Hash(uint3(strand, child, 5u)));
        lengthFactor = 0.8 + 0.3 * Hash(uint3(strand, child, 23u));
    }
    StrandMatrix sm = StrandMatrices[strand];
    float4x4 m = float4x4(float4(sm.r0, 0), float4(sm.r1, 0), float4(sm.r2, 0), float4(sm.r3, 1));
    float3 rootWorld = mul(float4(rootModel, 1), m).xyz;
    float3 p = PointWorld(strand, i, m, rootModel, rootWorld, lengthFactor);
    float3 seg = PointWorld(strand, min(i + 1, 3), m, rootModel, rootWorld, lengthFactor) - PointWorld(strand, i > 0 ? i - 1 : 0, m, rootModel, rootWorld, lengthFactor);
    float segLen = length(seg);
    float3 tangent = segLen > 1e-6 ? seg / segLen : float3(0, 1, 0);
    float3 tip = PointWorld(strand, 3, m, rootModel, rootWorld, lengthFactor) - rootWorld;
    float3 toCam = CameraPos - p;
    float dist = length(toCam);
    float3 sideDir = cross(tangent, toCam / max(dist, 1e-5));
    float sideLen = length(sideDir);
    sideDir = sideLen > 1e-5 ? sideDir / sideLen : float3(1, 0, 0);

    float radius = Points[strand * 4 + i].w * WidthScale;
    float worldPerPixel = 2.0 * dist / (abs(Proj._22) * ViewportSize.y);
    // Seen end-on a ribbon shrinks to a dot, so whorls show the deep roots and undercoat between strands (the reference's
    // crimson cores). Spread those dots wider at proportionally lower coverage so they average out instead of speckling
    // (sideLen = sin of the angle between strand and view).
    float halfWidth = max(radius, 0.5 * MinPixelWidth * worldPerPixel) * min(1.0 / max(sideLen, 1e-3), 3.0);
    // Coverage stands in for the reference strands the asset doesn't hold (CoverageScale). Close up it saturates, so spend
    // the rest on width; otherwise silhouettes thin out to see-through.
    float cover = halfWidth > 0 ? radius / halfWidth * CoverageScale : 0;
    halfWidth *= max(cover, 1.0);
    // Reference material: opaque to FadeStart of the length, then a linear fade to the tip. Done as a taper, which MSAA
    // smooths; fading alpha instead went through the per-sample dither and speckled the tips.
    float t = i / 3.0;
    halfWidth *= t <= FadeStart ? 1.0 : saturate(1.0 - (t - FadeStart) / (1.0 - FadeStart));

    VsOut o;
    o.world = p + sideDir * side * halfWidth;
    o.pos = mul(float4(o.world, 1), ViewProj);
    float4x4 last = float4x4(float4(sm.l0, 0), float4(sm.l1, 0), float4(sm.l2, 0), float4(sm.l3, 1));
    float3 lastPoint = PointWorld(strand, i, last, rootModel, mul(float4(rootModel, 1), last).xyz, lengthFactor);
    o.lastClip = mul(float4(lastPoint + o.world - p, 1), LastViewProj);
    o.tangent = tangent;
    o.growth = length(tip) > 1e-6 ? normalize(tip) : tangent;
    float4 rootClip = mul(float4(rootWorld, 1), ViewProj);
    float3 root = float3((rootClip.xy / rootClip.w * float2(0.5, -0.5) + 0.5) * ViewportSize, rootClip.w); // pixels, view distance
    o.t = t;
    o.coverage = saturate(cover);
    // Not the instance: the visible list's order changes every frame, and the strand's jitter and dither hash this.
    o.strand = strand * ChildCount + child;
    o.surface = float4(f16tof32(sm.color.x), f16tof32(sm.color.x >> 16), f16tof32(sm.color.y), f16tof32(sm.color.y >> 16));
    o.brightest = asfloat(sm.color.z);
    // Once per vertex instead of per fragment, as they are the same for the whole copy. The light comes from the game's item
    // around the root; PSMain takes the surface's light at its own pixel when the root is off-screen or anything hides it,
    // the item's own silhouette included.
    bool rootSeen = all(root.xy >= 4) && all(root.xy < ViewportSize - 4) && root.z > 0
        && !(UseSceneDepth != 0 && LinearDepth(SceneDepth.Load(int3(root.xy * DepthUvScale, 0))) < root.z - OwnSurface);
    // A root something hides (a hand under the cuff) takes the item's light around it too. At its own pixel (PSMain) the
    // light came from SurfaceLight's coarse levels, the coat-wide average: 3x its shaded neighbours (measured).
    bool smoothed = !rootSeen && UseSceneDepth != 0 && all(root.xy >= 0) && all(root.xy < ViewportSize) && root.z > 0;
    o.shade = float2(1.0 + (Hash(uint3(o.strand, 17u, 3u)) - 0.5) * 2.0 * HueJitter, rootSeen || smoothed ? 1 : 0);
    o.rootLight = 0;
    [branch] if (o.shade.y > 0) // one call: as ?: fxc ran SceneLit for every root
        o.rootLight = SceneLit(1.0, root.xy, rootSeen ? root.z : 0, o.surface.a, o.brightest, root.z);
    // The game draws hair, a tail or an arm resting on the item a few mm above its surface, inside the fur (grown strands are at
    // most 5 cm x LengthScale): strands rooted under it covered it and it showed through their gaps as dark streaks. Lying on
    // the fur instead, it hides them, so they aren't drawn (all vertices at w = 0). Something further in front leaves them to
    // the depth test, so fur still shows past its silhouette. The tip must lie over it too: an object pushed through a fur
    // tube sits just as close above the roots at its rim, but their tips stick out past its silhouette and must still show.
    float aboveRoot = root.z - LinearDepth(SceneDepth.Load(int3(root.xy * DepthUvScale, 0)));
    float4 tipClip = mul(float4(rootWorld + tip, 1), ViewProj);
    float2 tipPx = (tipClip.xy / tipClip.w * float2(0.5, -0.5) + 0.5) * ViewportSize;
    float aboveTipRoot = root.z - LinearDepth(SceneDepth.Load(int3(tipPx * DepthUvScale, 0)));
    // Only under something else: where the item's own surface lies over the root (SurfaceLight holds it there), a trim rolled
    // over the coat or a fold of the hem passed the same test, and as the coat swayed its strands popped in and out: flicker
    // along the trims and the hem in daylight (measured, swaying coat at 3 m: fur pixels over 10% off the mean of their
    // neighbouring frames 2.9% -> 0.15%, the same as without the game's light).
    // SurfaceLight (t11, s0) is bound only with the game's light: without it the slot held whatever the game left there.
    bool underItself = HasSceneColor != 0 && UseSceneDepth != 0 && SurfaceLight.SampleLevel(LinearClamp, root.xy / ViewportSize, 0).y > 0.5;
    if (HideBuried != 0 && UseSceneDepth != 0 && !underItself && all(root.xy >= 0) && all(root.xy < ViewportSize) && aboveRoot > OwnSurface && aboveRoot < 0.05 * LengthScale
        && tipClip.w > 0 && all(tipPx >= 0) && all(tipPx < ViewportSize) && aboveTipRoot > OwnSurface && aboveTipRoot < 0.05 * LengthScale)
        o.pos = 0;
    return o;
}

// View-space distance from a hardware depth value, valid for forward, reverse and infinite projections.
float LinearDepth(float d)
{
    return abs(Proj._43 / (d * Proj._34 - Proj._33));
}

// Whether any of a baked strand's drawn copies can show: inside the view, and not behind the farthest scene depth over the
// screen rectangle that bounds them. Conservative; PSMain's BehindScene still decides each pixel.
bool StrandVisible(uint strand, float4x4 m)
{
    if ((CullFlags & 1) == 0)
        return true;
    float3 rootModel = Points[strand * 4].xyz;
    float3 grown = mul(float4(Points[strand * 4 + 3].xyz - rootModel, 0), m).xyz * LengthScale; // root to tip, world
    float scale = max(length(m[0].xyz), max(length(m[1].xyz), length(m[2].xyz)));
    // Copies are up to 1.1x as long and root up to ChildSpread away; ribbons widen up to 3x end-on or by CoverageScale
    // (MinPixelWidth is added on screen below). Straight strands fit a sphere around their middle; droop bends a strand but
    // keeps its length, so drooping ones need one around the root.
    float reach = Gravity > 0 ? 1.1 : 0.55;
    float radius = length(grown) * reach + (ChildSpread + Points[strand * 4].w * WidthScale * max(3.0, CoverageScale)) * scale;
    float3 center = mul(float4(rootModel, 1), m).xyz + grown * (1.1 - reach);
    if ((FurStyle & 1u) != 0u)
    {
        // Wall Fur strands bend in any tangential direction up to ~0.48 * WallPileScale metres from the root.
        float wallLen = 0.48 * WallPileScale * scale;
        radius = max(radius, wallLen * 1.15 + (ChildSpread + 0.005 * WidthScale) * scale);
        center = mul(float4(rootModel, 1), m).xyz;
    }
    float4 c = mul(float4(center, 1), ViewProj);
    float nearest = c.w - radius;
    if (nearest <= 0.2) // reaches the game's near plane (0.1 m) or behind the camera: projected bounds don't hold
        return true;
    // The sphere's exact screen bounds, from the tangents in view space (the game's projection is symmetric, no offset).
    float2 v = c.xy / float2(Proj._11, Proj._22);
    float denominator = c.w * c.w - radius * radius;
    float2 t = sqrt(v * v + denominator);
    float2 lo = (v * c.w - radius * t) / denominator * float2(Proj._11, Proj._22);
    float2 hi = (v * c.w + radius * t) / denominator * float2(Proj._11, Proj._22);
    float margin = 1.5 * MinPixelWidth + 1.0;
    float2 pmin = float2(lo.x * 0.5 + 0.5, 0.5 - hi.y * 0.5) * ViewportSize - margin;
    float2 pmax = float2(hi.x * 0.5 + 0.5, 0.5 - lo.y * 0.5) * ViewportSize + margin;
    if (any(pmax < 0) || any(pmin >= ViewportSize))
        return false;
    if ((CullFlags & 2) == 0)
        return true;
    // In depth texels, then the level where the rectangle spans at most 4 x 4 texels (or the 1 x 1 top, which covers all).
    // 2 x 2 at a level twice as coarse kept every strand within ~128 px of a silhouette at 3 m.
    float2 dmin = max(pmin, 0) * DepthUvScale, dmax = min(pmax, ViewportSize - 1) * DepthUvScale;
    float extent = max(max(dmax.x - dmin.x, dmax.y - dmin.y), 1.0);
    uint level = min((uint)max(ceil(log2(extent / 3.0)) - 1.0, 0.0), HiZLevels - 1);
    uint2 a = (uint2)dmin >> (level + 1), b = (uint2)dmax >> (level + 1), last = max(HiZSize >> level, 1u) - 1;
    float farthest = 0;
    [unroll] for (uint y = 0; y < 4; y++)
        [unroll] for (uint x = 0; x < 4; x++)
            farthest = max(farthest, HiZ.Load(int3(min(min(a + uint2(x, y), b), last), level)));
    return nearest <= farthest + DepthBiasMeters;
}

groupshared uint groupBuckets[DepthBuckets], groupBase[DepthBuckets];

// Logarithmic in view distance from 0.1 to 100 m: about 8 cm wide at 3 m.
uint DepthBucket(float distance)
{
    return (uint)clamp(log2(max(distance, 0.1) / 0.1) * (DepthBuckets / log2(1000.0)), 0.0, DepthBuckets - 2.0); // keys stay below ~0
}

// SkinMatrix and colour per visible baked strand, once per frame instead of in each of its children's 8 vertices, and its key
// in the front-to-back list of strands to draw (see DepthBuckets). Threads of the last group past the buffer's end read zeros and their writes are dropped (out-of-bounds UAV
// writes are discarded).
[numthreads(64, 1, 1)]
void CSStrandMatrices(uint3 id : SV_DispatchThreadID, uint index : SV_GroupIndex)
{
    for (uint b = index; b < DepthBuckets; b += 64)
        groupBuckets[b] = 0;
    GroupMemoryBarrierWithGroupSync();
    float4x4 m = SkinMatrix(Skins[id.x], 0);
    bool visible = id.x < DrawnStrands && StrandVisible(id.x, m);
    // Of the strands in view, last frame's seen ones and a rotating eighth of the rest, which finds fur that other fur uncovers
    // within 8 frames. The image is the same while every strand that shows is among them: each sample shows the nearest anyway.
    if ((CullFlags & 4) != 0)
    {
        if (id.x < DrawnStrands && !visible)
            Seen[SeenBase + id.x] = 1; // so it draws in full once in view
        visible = visible && (id.x >= SeenDrawn || LastSeen[id.x] != 0 || ((id.x + FrameIndex) & 7) == 0);
    }
    // Only VSMain reads the record, through the visible list.
    [branch] if (visible)
    {
        float4x4 last = SkinMatrix(Skins[id.x], MaxBones);
        StrandMatrix o;
        o.r0 = m[0].xyz; o.r1 = m[1].xyz; o.r2 = m[2].xyz; o.r3 = m[3].xyz;
        o.l0 = last[0].xyz; o.l1 = last[1].xyz; o.l2 = last[2].xyz; o.l3 = last[3].xyz;
        uint2 surface = StrandSurfaces[id.x];
        float brightest;
        float4 c = SurfaceColor(surface.x, UnpackUv(surface.y), 0, 0, true, brightest);
        o.color = uint3(f32tof16(c.r) | f32tof16(c.g) << 16, f32tof16(c.b) | f32tof16(c.a) << 16, asuint(brightest));
        StrandMatricesOut[id.x] = o;
    }
    // By the root's view distance, the place counted per group first: one global atomic per group and bucket, not per strand.
    uint bucket = 0, place = 0;
    if (visible)
    {
        bucket = DepthBucket(mul(float4(mul(float4(Points[id.x * 4].xyz, 1), m).xyz, 1), ViewProj).w);
        InterlockedAdd(groupBuckets[bucket], 1, place);
    }
    GroupMemoryBarrierWithGroupSync();
    for (uint k = index; k < DepthBuckets; k += 64)
        if (groupBuckets[k] > 0)
            InterlockedAdd(Buckets[k], groupBuckets[k], groupBase[k]);
    GroupMemoryBarrierWithGroupSync();
    if (id.x < DrawnStrands)
        StrandKeys[id.x] = visible ? bucket << 24 | (groupBase[bucket] + place) : ~0u;
}

[numthreads(8, 8, 1)]
void CSSeen(uint3 id : SV_DispatchThreadID)
{
#ifdef FUR_1X
    uint w, h;
    StrandIds.GetDimensions(w, h);
    if (any(id.xy >= uint2(w, h)))
        return;
    uint v = StrandIds.Load(int3(id.xy, 0));
    if (v != 0)
        Seen[v - 1] = 1;
#else
    uint w, h, samples;
    StrandIds.GetDimensions(w, h, samples);
    if (any(id.xy >= uint2(w, h)))
        return;
    for (uint s = 0; s < samples; s++)
    {
        uint v = StrandIds.Load(id.xy, s);
        if (v != 0)
            Seen[v - 1] = 1;
    }
#endif
}

groupshared uint scanned[DepthBuckets];

[numthreads(DepthBuckets, 1, 1)]
void CSBucketOffsets(uint index : SV_GroupIndex)
{
    uint count = Buckets[index];
    scanned[index] = count;
    GroupMemoryBarrierWithGroupSync();
    for (uint step = 1; step < DepthBuckets; step <<= 1)
    {
        uint add = index >= step ? scanned[index - step] : 0;
        GroupMemoryBarrierWithGroupSync();
        scanned[index] += add;
        GroupMemoryBarrierWithGroupSync();
    }
    Buckets[DepthBuckets + index] = scanned[index] - count;
    if (index == DepthBuckets - 1)
        DrawArgs.Store(ArgsOffset + 4, scanned[index] * ChildCount);
}

[numthreads(64, 1, 1)]
void CSScatter(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= DrawnStrands)
        return;
    uint key = StrandKeys[id.x];
    if (key != ~0u)
        VisibleStrandsOut[Buckets[DepthBuckets + (key >> 24)] + (key & 0xFFFFFF)] = id.x;
}

// Hi-Z mip 0 from the scene depth (sky and texels past its edge are infinitely far), then each mip from the one below.
[numthreads(8, 8, 1)]
void CSHiZFirst(uint3 id : SV_DispatchThreadID)
{
    uint w, h;
    SceneDepth.GetDimensions(w, h);
    float farthest = 0;
    [unroll] for (uint k = 0; k < 4; k++)
    {
        uint2 p = id.xy * 2 + uint2(k & 1, k >> 1);
        farthest = max(farthest, all(p < uint2(w, h)) ? LinearDepth(SceneDepth.Load(int3(p, 0))) : 1e30);
    }
    HiZDest[id.xy] = farthest;
}

[numthreads(8, 8, 1)]
void CSHiZDown(uint3 id : SV_DispatchThreadID)
{
    float farthest = 0;
    [unroll] for (uint k = 0; k < 4; k++)
        farthest = max(farthest, HiZSource.Load(int3(id.xy * 2 + uint2(k & 1, k >> 1), 0)));
    HiZDest[id.xy] = farthest;
}

// Blender's AgX view transform (the reference render's), minimal fit by bwrensch / iolite-engine.com. Linear Rec.709 in,
// display-encoded out. Matrices are written as GLSL column vectors, so they multiply from the left with mul(v, M).
float3 Agx(float3 c)
{
    const float3x3 inset = float3x3(0.842479062253094, 0.0423282422610123, 0.0423756549057051,
                                    0.0784335999999992, 0.878468636469772, 0.0784336,
                                    0.0792237451477643, 0.0791661274605434, 0.879142973793104);
    const float3x3 outset = float3x3(1.19687900512017, -0.0528968517574562, -0.0529716355144438,
                                     -0.0980208811401368, 1.15190312990417, -0.0980434501171241,
                                     -0.0990297440797205, -0.0989611768448433, 1.15107367264116);
    const float minEv = -12.47393, maxEv = 4.026069;
    float3 x = (clamp(log2(max(mul(c, inset), 1e-10)), minEv, maxEv) - minEv) / (maxEv - minEv);
    float3 x2 = x * x, x4 = x2 * x2;
    x = 15.5 * x4 * x2 - 40.14 * x4 * x + 31.96 * x4 - 6.868 * x2 * x + 0.4298 * x2 + 0.1191 * x - 0.00232;
    return saturate(mul(x, outset));
}

bool BehindScene(float4 pos)
{
    return UseSceneDepth != 0 && LinearDepth(pos.z) > LinearDepth(SceneDepth.Load(int3(pos.xy * DepthUvScale, 0))) + DepthBiasMeters;
}

// Whether back-buffer pixel p shows a surface brighter in colour than the item (SurfaceColor's 'brightest') can be: GBuffer 2
// holds, squared, colour table row x diffuse map squared on the items' pixels (measured), so the item never exceeds its row.
// Such a surface can lie within OwnSurface of the coat, like a tail or horns resting on it or the chin over a collar, and with a
// dark dye the gain made its brightness up to 16x too bright: white fur. Always false without GBuffer 2 (reads 0).
bool BrighterThanItem(int2 p, float brightest)
{
    float3 g = SceneAlbedo.Load(int3(float2(p) * DepthUvScale, 0)).rgb;
    return dot(g * g, Luminance) > brightest * 1.5;
}

// Whether back-buffer pixel p shows a surface of another hue than 'albedo' (SurfaceColor's): GBuffer 2's diffuse colour there
// is more than about 14 degrees off it. Another object can lie within OwnSurface of the item and pass the depth test: a
// retainer standing against the coat put its axe and jacket into SurfaceLight, darker than the dye so BrighterThanItem kept
// them, and with the red dye's gain the strands lit from there came out 7x too bright, flickering as it moved (measured).
// Can't tell surfaces of the same hue apart (a hand on a pale trim). Always false without GBuffer 2 or without the item's
// colour table.
bool OtherHue(int2 p, float3 albedo)
{
    float3 g = SceneAlbedo.Load(int3(float2(p) * DepthUvScale, 0)).rgb;
    g *= g;
    return dot(albedo, 1) > 0 && dot(g, 1) > 0 && dot(g, albedo) < 0.97 * length(g) * length(albedo);
}

// SurfaceLight and Overlaid around back-buffer point 'at', blurred as one trilinear read at 'lod' would, but through 3x3 reads two
// levels finer, 2.5 of their texels apart (weights 1-2-1). One read averages its texels' boxes, which sit on the screen's grid, so
// as the coat slid past them the light read across a shadow edge rose and fell: by a median 5% and up to 29% within a texel, a
// wave that moved with the camera (Hikari's striped shadows, worst at SceneSmoothing 1; emulated offline at 2560 and 3440 px
// wide, lods 0.8-6.4; in game the change from one read to these was grid-locked, 11x the power on the screen's axes). The reads
// keep it to 1.4% from lod 2.5 up (8% at 0.8, inside a level-0 texel), at the same edge width. 4 equal reads at the corners did
// as well on edges but read the light half a texel beside the root, not at it: trims' edges changed by up to 20% (in game).
float4 SurfaceLightAround(float2 at, float lod)
{
    float2 uv = at / ViewportSize, step = exp2(lod - 2) * 2.5 / (float2)SurfaceLightSize;
    float4 sum = 0;
    [unroll] for (int y = -1; y <= 1; y++)
        [unroll] for (int x = -1; x <= 1; x++)
            sum += (2 - abs(x)) * (2 - abs(y)) * SurfaceLight.SampleLevel(LinearClamp, uv + float2(x, y) * step, lod - 2);
    return sum / 16;
}

float2 OverlaidAround(float2 at, float lod)
{
    float2 uv = at / ViewportSize, step = exp2(lod - 2) * 2.5 / (float2)SurfaceLightSize;
    float2 sum = 0;
    [unroll] for (int y = -1; y <= 1; y++)
        [unroll] for (int x = -1; x <= 1; x++)
            sum += (2 - abs(x)) * (2 - abs(y)) * Overlaid.SampleLevel(LinearClamp, uv + float2(x, y) * step, lod - 2);
    return sum / 16;
}

// Scales by how brightly the game lit its coat at pixel 'at', and tints by the colour of that light (LightTint), so the fur
// follows the scene's sun, lamps and shadows. Not the coat texture's colour; averaged over about 9 px so texture detail doesn't
// streak along strands. 'depth' > 0: the surface is seen at 'at' (a seen root, the undercoat); 'depth' 0: no point of the
// surface is known there (a strand's own pixel lies behind the strand). 'gain' and 'brightest' are SurfaceColor's (used
// without scene depth, where SurfaceLight, which holds light already, isn't made).
// SceneSmoothing blends the taps towards SurfaceLight averaged over about a strand's length on screen at 'viewDepth': the game
// lit the mesh under the fur, and its shading finer than the fur's length (a sleeve's shadow on the body, the fold under a
// collar) has no counterpart on the fuller fur volume, where it showed as dark blotches.
float3 SceneLit(float3 color, float2 at, float depth, float gain, float brightest, float viewDepth)
{
    if (HasSceneColor == 0 || SceneLighting <= 0)
        return color;
    static const int2 taps[5] = { int2(0, 0), int2(-4, -4), int2(4, -4), int2(-4, 4), int2(4, 4) };
    static const float SurfaceSamples = 32; // pixels a SurfaceLight texel must hold for full trust (the fallback below); 16 still left a third of those flashes, 32 a ninth
    float luma = 0, count = 0; // the light: luminance x gain, as SurfaceLight holds it
    float2 tinted = 0; // luma x LightTint, so the brighter taps decide the hue
    [branch] if (UseSceneDepth == 0) // no SurfaceLight without scene depth: point taps, any surface no brighter than the item
    {
        [unroll] for (int k = 0; k < 5; k++)
        {
            int2 p = int2(at) + taps[k];
            if (any(p < 0) || any(p >= int2(ViewportSize)) || BrighterThanItem(p, brightest)) // off screen: Load reads black
                continue;
            float4 s = SceneLuma.Load(int3(p, 0));
            luma += s.x * gain;
            tinted += s.x * gain * s.zw;
            count++;
        }
    }
    else if (depth > 0) // depth 0: no point of the surface is known here, so only the strand-length level and the fallback
    {
        // Around a seen root: SurfaceLight over the 9 px square the root's five point taps spanned. The taps compared each pixel
        // with the root's depth, so away from the camera, where 4 px are centimetres, a tilted stretch (the hem seen from above)
        // kept one or two of them, a different one or two every frame as the coat swayed: the hem flickered in daylight
        // (measured: light multiplier 0.07 <-> 0.19 between frames). SurfaceLight compares each pixel with the mesh's own depth
        // there and averages all of them.
        // The square shrinks with distance to a third of a strand's length on screen (8 px up close, at least 2): a fixed 8 px
        // spanned half a trim's width at 12 m, which took its shading (lit side, dark edges) and made it a flat grey band that
        // looked wider than the same coat seen up close and shrunk (Hikari's report on 0.6.2).
        // Keep partial coverage at trim edges. The strand-length level used to fill in the rest,
        // and at a distance, where the square is 2-3 px and a trim's edge holds part of it, that washed the lit side over the
        // shaded one: Hikari's soft diagonal light across the trims when zooming out (0.6.5 vs without the fill at 10 m, frozen:
        // 4.4 mean difference, noise 0.6). Flicker stayed the same without it (15 m 0.43% -> 0.34%, 4 m 0.035% -> 0.051%,
        // a 4-14 m zoom 5.23% -> 5.32% of fur pixel-frames).
        float rootPixels = 0.05 * LengthScale * Proj._22 * 0.5 * ViewportSize.y / max(viewDepth, 0.1);
        float near = log2(max(clamp(rootPixels / 3, 2, 8) * SurfaceLightSize.y / ViewportSize.y, 1));
        float4 s = SurfaceLightAround(at, near);
        // In rain a lone accepted pixel lit a whole square of rejected roots. Use the wider fallback there.
        if (s.y > 0 && (s.y >= 0.25 || SceneLuma.Load(int3(at, 0)).y > 0))
        {
            luma = s.x / s.y;
            tinted = s.zw / s.y;
            count = 1;
        }
    }
    // SurfaceLight (t11) is made and bound only with scene depth: without it, only the taps. Read at any SceneSmoothing, for
    // the outline fix below and the roots without taps.
    [branch] if (UseSceneDepth != 0)
    {
        // Grown strands are up to 5 cm x LengthScale; SurfaceLight's texels are ViewportSize / SurfaceLightSize pixels.
        float strandPixels = 0.05 * LengthScale * Proj._22 * 0.5 * ViewportSize.y / max(viewDepth, 0.1);
        float lod = log2(max(max(strandPixels, 16) * SurfaceLightSize.y / ViewportSize.y, 1));
        // Only a hidden surface near this root's own depth counts: legs over the lining behind the front trims are a strand
        // length away on screen, 20-30 cm deeper, and gave the trims' shaded side leg-shaped patches of the roll's average
        // light (Hikari's "beams of light" across the shadow, measured: 23% of the crop changed by ignoring it).
        float2 overlaid = OverlaidAround(at, lod);
        float reach = 0.05 * LengthScale; // a strand's length
        float hidden = overlaid.y > 0 ? overlaid.x * saturate(2 - abs(overlaid.x / overlaid.y - viewDepth) / reach) : 0;
        float4 s = 0;
        [branch] if (count == 0 || SceneSmoothing > 0 || hidden > 0) // else its weight below is 0: the near square stays
            s = SurfaceLightAround(at, lod);
        if (s.y > 0.05) // less coverage: a sliver of the item, as unsteady as the finer levels in the fallback below
        {
            // Without taps, trusted by how many of the surface's pixels the texel holds (4^lod), as the fallback's levels are;
            // the fallback fills in the rest instead of the light falling towards 0.
            // Where something lies over the item (a tail on the coat) the game shades the surface beside it dark and hides the
            // rest of this texel: the taps and the texel's average both held only that dark rim, and the fur around the tail
            // drew its outline (gone at SceneSmoothing 1, measured by eye). So the taps give way to the average by the share
            // of the texel hidden that way, and the level 4 x as far around fills that share by its own coverage, as the
            // fallback's levels fill each other. Not where the item just ends (a silhouette, a hem): there it took the light of
            // the whole roll, at any SceneSmoothing above 0, and collars, cuffs and hems lost their shading (measured: the
            // whole change from 0 to 1%). The hidden share is read above.
            float w = count > 0 ? lerp(SceneSmoothing, 1, saturate(hidden * 4)) * saturate(s.y * 20 - 1) // from the 0.05 above, not a jump
                : saturate(s.y * exp2(2 * lod) / SurfaceSamples);
            [branch] if (hidden > 0) // most roots: these 9 reads skipped
                s += hidden * SurfaceLightAround(at, lod + 2);
            luma = lerp(count > 0 ? luma / count : 0, s.x / s.y, w);
            tinted = lerp(count > 0 ? tinted / count : 0, s.zw / s.y, w);
            count = count > 0 ? 1 : w;
        }
    }
    // No surface here: a strand past the silhouette whose root is off-screen or hidden, up close hundreds of pixels from the
    // surface it grows from. Unscaled it would glow in any scene darker than daylight. Each coarser level of the surface's light
    // fills in what the finer ones lack, by its coverage, and less where its texel holds fewer than SurfaceSamples of the
    // surface's pixels: with a retainer in front of the coat only a sliver showed, the two finer levels held 0.5 and 4 pixels
    // whose light jumped 0.14 to 0.72 between frames, and at a third of the weight that flashed the strands there (measured).
    if (count < 1 && UseSceneDepth != 0)
    {
        static const float sides[4] = { 7, 5, 3, 0 }; // log2 of the level's longer side: 128, 32, 8 and 1 texels
        float top = log2(max(SurfaceLightSize.x, SurfaceLightSize.y));
        [unroll] for (int k = 0; k < 4; k++)
        {
            uint level = (uint)max(top - sides[k], 0);
            // The 8 and 1 texel levels as they are: the last is the coat-wide average, which taps clamped at the edges would skew.
            float4 s = k < 2 ? SurfaceLightAround(at, level) : SurfaceLight.SampleLevel(LinearClamp, at / ViewportSize, level);
            float2 texel = (float2)SurfaceLightSize / max(SurfaceLightSize >> level, 1); // SurfaceLight pixels per texel side
            s *= saturate(s.y * texel.x * texel.y / SurfaceSamples);
            luma += (1 - count) * s.x;
            tinted += (1 - count) * s.zw;
            count += (1 - count) * s.y;
        }
    }
    float2 rb = luma > 1e-6 ? tinted / luma : 1;
    float3 tint = float3(rb.x, max((1 - Luminance.r * rb.x - Luminance.b * rb.y) / Luminance.g, 0), rb.y);
    return count > 0 ? color * lerp(1.0, luma / count * SceneGain * tint, SceneLighting) : color;
}

// The colour of the light on a pixel the game lit as 'scene' (linear) from diffuse colour 'albedo' (GBuffer 2, squared): their
// ratio, as red and blue at luminance 1 (green follows; 1, 1 = white). A channel the albedo (nearly) lacks says nothing about
// the light (what the game shows there is sheen and ambient), so it takes the mean of the others: a red dye under a white lamp
// stays white, not red. White where the albedo is unknown (no GBuffer 2) or too dark in every channel.
float2 LightTint(float3 scene, float3 albedo)
{
    float3 trusted = albedo >= 0.05;
    float n = dot(trusted, 1);
    if (n == 0)
        return 1;
    float3 light = scene / max(albedo, 0.05);
    light = lerp(dot(light * trusted, 1) / n, light, trusted);
    float l = dot(light, Luminance);
    return l > 1e-6 ? clamp(light.rb / l, 0, 3) : 1;
}

// Whether the frame (linear) shows something other than the surface whose diffuse colour 'albedo' GBuffer 2 holds: the soft
// edges of hair and tails, which the game draws after its lighting, into neither GBuffer 2 nor depth. Over a red dye, white hair
// there read as light on the coat, and the dye's gain made the strands around it glow. Over 15% of the frame's luminance is
// then in channels the colour lacks, beyond what a light tinted up to LightTint's clamp puts there. At half, as before, a few
// percent of white hair over a red dye in shade still passed and read as 2-3x the light (p90 of the coat within 7 px of hair
// and tail 2.9x the coat's median, 1.2x now, 1.4x elsewhere): a bright strip under the collar and an arc round the tail, seen
// from behind. 0.02% of the coat elsewhere is caught (measured). Never true for a colour lacking no channel (white, grey,
// black) or without GBuffer 2.
bool Unexplained(float3 scene, float3 albedo)
{
    float3 trusted = albedo >= 0.05;
    float n = dot(trusted, 1);
    if (n == 0)
        return false;
    float light = dot(scene / max(albedo, 0.05) * trusted, 1) / n;
    float excess = dot(max(scene - albedo * 3 * light, 0), Luminance);
    return excess > 0.002 && excess > 0.15 * dot(scene, Luminance);
}

// What SceneLit reads, once per pixel instead of per tap and fragment.
float4 PSSceneLuma(float4 pos : SV_Position) : SV_Target
{
    int2 p = int2(pos.xy);
    // FFXIV's scene colour buffer (RTM+0x068, R16G16B16A16_FLOAT) holds extended gamma-encoded scene colour
    // (1:1 with BackBuffer over [0, 1], with peaks > 1.0 shoulder-compressed later by bloom/tone-mapping).
    float3 raw = SceneColor.Load(int3(p, 0)).rgb;
    float3 scene = pow((FurStyle & 2u) != 0u ? clamp(raw, 0.0, 1.5) : saturate(raw), OutputGamma);
    float3 albedo = SceneAlbedo.Load(int3(float2(p) * DepthUvScale, 0)).rgb;
    albedo *= albedo;
    // Depth 0 (as off-screen) keeps SceneLit and PSSurfaceLight from taking light there.
    float depth = Unexplained(scene, albedo) ? 0 : LinearDepth(SceneDepth.Load(int3(float2(p) * DepthUvScale, 0)));
    return float4(dot(scene, Luminance), depth, LightTint(scene, albedo));
}

float4 Output(float3 color)
{
    color *= Exposure;
    float3 display;
    [branch] if (AgxToneMap >= 1) // the default: skip the gamma curve it would blend away
        display = Agx(color);
    else
        display = lerp(pow(saturate(color), 1.0 / OutputGamma), Agx(color), AgxToneMap);
    return float4(display, 1.0);
}

// How directly the view looks down into the fur (cosine between view and fur direction). Fitted to Cycles renders of the
// reference fur on this coat: the colour exponent barely moves until facing 0.7, then climbs steeply (about facing^8).
// A broad (linear) response tinted all camera-facing fur, which showed through the pale side-on strands near silhouettes.
float LookingIn(float facing)
{
    return pow(saturate(facing), 8.0);
}

// Seen end-on, the asset's sparse strands (a fraction of the reference density) let the dark roots and undercoat show between
// the tips where a full pelt would hide them: a dark groove that follows the camera. How much to shade those as tips instead
// (still saturated by LookingIn: the reference's whorl cores are crimson, not black).
float EndOn(float facing)
{
    return 0.8 * smoothstep(0.5, 1.0, facing);
}

// The coat surface under the fur, in the emitter's colour (reference Material.004: fur colour x 0.3, rough metal). Without it
// the game's own coat shows through wherever the fur is seen end-on or thins out.
struct UnderOut
{
    float4 pos : SV_Position;
    float3 world : WORLDPOS;
    float3 normal : NORMAL;
    nointerpolation uint material : MATERIAL; // as MeshSurfaces.x
    float2 uv : TEXCOORD;
    float4 lastClip : LASTCLIP; // clip position last frame
};

UnderOut VSUnder(uint vid : SV_VertexID)
{
    MeshVertex v = MeshVertices[vid];
    float4x4 m = SkinMatrix(MeshSkins[vid], 0);
    UnderOut o;
    o.world = mul(float4(v.position, 1), m).xyz;
    o.lastClip = mul(float4(mul(float4(v.position, 1), SkinMatrix(MeshSkins[vid], MaxBones)).xyz, 1), LastViewProj);
    o.normal = mul(float4(v.normal, 0), m).xyz;
    o.pos = mul(float4(o.world, 1), ViewProj);
    uint2 surface = MeshSurfaces[vid];
    o.material = surface.x;
    o.uv = UnpackUv(surface.y);
    return o;
}

float4 PSUnder(UnderOut i, out float2 motion : SV_Target1, out uint strandId : SV_Target2) : SV_Target
{
    motion = MotionOf(i.lastClip, i.pos.xy);
    strandId = 0; // hides the strands behind it
    if (BehindScene(i.pos))
        discard;
    float3 n = normalize(i.normal);
    n *= dot(n, CameraPos - i.world) < 0 ? -1.0 : 1.0;
    float diffuse = saturate(dot(n, normalize(LightDir)) * 0.5 + 0.5);
    // Lit like a strand root: light reaches the surface through the fur (absorption as in PSMain at the root).
    float facing = dot(n, normalize(CameraPos - i.world));
    float brightest;
    float4 surface = SurfaceColor(i.material, i.uv, ddx(i.uv), ddy(i.uv), true, brightest);
    float looking = Absorption * FacingDepth * LookingIn(facing);
    float3 albedo = surface.rgb * UndercoatDarken * pow(max(surface.rgb, 1e-3), Absorption + looking);
    albedo = lerp(albedo, surface.rgb * pow(max(surface.rgb, 1e-3), looking), EndOn(facing)); // the gaps between end-on strands, shaded like their tips (PSMain at t = 1)
    return Output(SceneLit(albedo * (AmbientColor + diffuse * LightIntensity), i.pos.xy, LinearDepth(i.pos.z), surface.a, brightest, LinearDepth(i.pos.z)));
}

// The view depth of this mesh, drawn at 'pos' into a target of 'size' pixels, at the point where the game took back-buffer
// pixel p's depth: carried along the mesh's slope from its own pixel. The game's depth texel is centred on its own grid and
// shifted by SceneJitter, a new fraction of a pixel every frame (TAA, DLAA, DLSS, FSR), and SurfaceLight's pixels fall up to
// half a pixel off that grid. On a slope seen nearly edge-on (the hem from above, 15 m away) that fraction of a pixel is more
// than OwnSurface deep, so a different part of the surface failed the depth test every frame and the light taken from the rest
// changed with it: the hem flickered in daylight (measured: under the hem 175 of 843 pixels kept in every frame, the light
// 14% off between frames in a 4-frame cycle; frozen in GPose at noon, the lower coat at 15 m went from 1.05% of fur pixels over
// 10% off their neighbouring frames to 0.01%, as without the game's light).
float MeshDepthAt(float4 pos, float2 size, int2 p)
{
    float z = LinearDepth(pos.z);
    float2 scale = ViewportSize / size;
    float2 sampled = (floor(float2(p) * DepthUvScale) + 0.5) / DepthUvScale - SceneJitter; // back-buffer pixels, as ViewProj places them
    float2 d = sampled / scale - pos.xy; // in this target's pixels
    return z + ddx(z) * d.x + ddy(z) * d.y;
}

// Into SurfaceLight, with VSUnder: what the game lit where its surface is the one this mesh draws (not what is in front of it).
// SurfaceLight is smaller than the back buffer (2048x1024 at 2560x1440 and 3440x1440), so a texel spans 1-2 pixels a side (less when
// the game renders at a lower resolution than the buffer's): every
// pixel under it counts, by the share of it the texel covers. One pixel per texel left 20% of the columns unread at 2560, 40% at
// 3440 and 47% at 1920, and 29% of the rows at 1440.
float4 PSSurfaceLight(UnderOut i) : SV_Target
{
    float2 lo = floor(i.pos.xy) * ViewportSize / SurfaceLightSize, hi = (floor(i.pos.xy) + 1) * ViewportSize / SurfaceLightSize;
    float brightest;
    float3 albedo;
    float gain = SurfaceColor(i.material, i.uv, ddx(i.uv), ddy(i.uv), false, brightest, albedo).a;
    float3 sum = 0; // luminance and luminance x LightTint, by overlap
    float weight = 0;
    [unroll] for (int y = 0; y < 3; y++) // under 2 pixels a side, so at most 3 pixels
        [unroll] for (int x = 0; x < 3; x++)
        {
            int2 p = int2(lo) + int2(x, y);
            float2 overlap = saturate(min(hi, float2(p + 1)) - max(lo, float2(p)));
            float4 s = SceneLuma.Load(int3(p, 0));
            if (overlap.x * overlap.y <= 0 || abs(s.y - MeshDepthAt(i.pos, SurfaceLightSize, p)) > OwnSurface
                || BrighterThanItem(p, brightest) || OtherHue(p, albedo))
                continue;
            sum += overlap.x * overlap.y * float3(s.x, s.x * s.zw);
            weight += overlap.x * overlap.y;
        }
    if (weight <= 0)
        discard;
    // Light, not luminance: strands of another colour read it, and a pale trim's luminance at a red dye's gain lit the red fur
    // beside it 2.7x too bright (measured). Coverage stays 1 wherever the surface shows: the readers count texels, not pixels.
    sum *= gain / weight;
    return float4(sum.x, 1, sum.yz);
}

// Into Overlaid, with VSUnder after PSSurfaceLight: the item's surface lies under something else (a tail, hair, a hand). This
// mesh is here, no surface of the item shows (SurfaceLight holds none) and the frame shows something no farther than the mesh.
// Not where the item's own front hides its back (SurfaceLight holds the front), nor past its silhouette (no mesh there).
// Along the item's own seams (a cuff's edge over the sleeve) SurfaceLight's coarser pixels land past the edge and leave holes a
// pixel or two wide, which made the cuff and collar lose their shading like the tail's rim (measured): only a hole with no
// surface 2 pixels around counts.
float2 PSOverlaid(UnderOut i) : SV_Target
{
    int2 p = int2(i.pos.xy * ViewportSize / SurfaceLightSize);
    float depth = SceneLuma.Load(int3(p, 0)).y; // 0 at the soft edges of hair (Unexplained)
    if (depth > MeshDepthAt(i.pos, SurfaceLightSize, p) + OwnSurface)
        discard;
    [unroll] for (int y = -2; y <= 2; y += 2)
        [unroll] for (int x = -2; x <= 2; x += 2)
            if (SurfaceLight.Load(int3(int2(i.pos.xy) + int2(x, y), 0)).y > 0)
                discard;
    return float2(1, 1 / max(LinearDepth(i.pos.z), 0.01)); // blended by MAX: the nearest hidden layer (the coat under a tail, not the far side behind the body)
}

float4 PSMain(VsOut i, uint geometry : SV_Coverage, out uint coverage : SV_Coverage, out float2 motion : SV_Target1,
              out uint strandId : SV_Target2) : SV_Target
{
    coverage = 0xFF;
    motion = MotionOf(i.lastClip, i.pos.xy);
    strandId = SeenBase + i.strand / ChildCount + 1;
    if (BehindScene(i.pos))
        discard;
    if (DebugSolid != 0)
        return float4(1, 0, 1, 1);

    float alpha = i.coverage * Opacity;
    // Stochastic transparency per MSAA sample, stratified: of the samples this strand covers, keep alpha of them (the
    // fraction dithered), starting at a random sample per strand and pixel so overlapping strands still add up.
    // Independent per-sample coin flips gave a pixel at alpha 0.2 anywhere from 0 to 4 of 8 samples (speckled tips).
    uint bits = HashU(uint3(i.pos.xy, (TemporalDither != 0 ? FrameIndex : 0u) + i.strand * 7919u));
    uint kept = (uint)(alpha * countbits(geometry) + (bits & 0xFFFF) / 65536.0);
    uint turn = (bits >> 16) & (SampleCount - 1); // SampleCount is 4 or 8
    // Rotate the covered samples so 'turn' is bit 0, keep the lowest 'kept' of them (the shortest prefix holding that many,
    // by binary search on countbits), rotate back.
    uint all = (1u << SampleCount) - 1;
    uint rot = ((geometry >> turn) | (geometry << (SampleCount - turn))) & all;
    uint n = 0;
    [unroll] for (uint b = 4; b > 0; b >>= 1)
        n = countbits(rot & ((1u << (n + b)) - 1)) < kept ? n + b : n;
    uint keep = kept > 0 ? rot & ((2u << n) - 1) : 0;
    coverage = ((keep << turn) | (keep >> (SampleCount - turn))) & all;
    if (coverage == 0)
        discard;

    // Kajiya-Kay with very rough highlights (reference: roughness 1).
    float3 t = normalize(i.tangent);
    float3 v = normalize(CameraPos - i.world);
    float3 l = normalize(LightDir);
    float tl = dot(t, l);
    // Kajiya-Kay alone goes dark wherever strands point at the light; blend with soft wrap lighting on the growth
    // direction (≈ coat surface normal) to get the multiple-scattering look of the reference hair material.
    float kk = sqrt(saturate(1.0 - tl * tl));
    float surface = saturate(dot(normalize(i.growth), l) * 0.5 + 0.5);
    float diffuse = lerp(kk, surface, SurfaceLighting);
    float3 h = normalize(l + v);
    float th = dot(t, h);
    // Reference hair roughness is 1: the white reflection lobe is very broad (a sheen), not a sharp highlight.
    float spec = pow(sqrt(saturate(1.0 - th * th)), 3.0) * Specular;

    float3 albedo = i.surface.rgb * i.shade.x;
    // Light reaching deep into the fur has passed through many strands (Beer-Lambert: colour^path), which makes roots and
    // fur seen end-on (looking down into it) darker and more saturated, like the reference's magenta partings.
    // Looking down into the fur, the light comes back through many strands whatever depth they end at, so that part isn't
    // scaled by depth: scaled, EndOn cancelled it where the reference's crimson whorl cores and partings are darkest.
    float cosView = dot(normalize(i.growth), v);
    float buried = (1.0 - i.t) * (1.0 - EndOn(cosView));
    albedo *= pow(max(i.surface.rgb, 1e-3), Absorption * (buried + FacingDepth * LookingIn(cosView)));
    // Light reaching this depth of the fur (reference: colour x intercept, black at the root). It shades the sheen too, or
    // roots go grey wherever they are seen side-on (silhouettes, partings).
    float shadow = lerp(RootDarken, 1.0, 1.0 - buried);
    float3 color = (albedo * (AmbientColor + diffuse * LightIntensity) + spec * LightIntensity) * shadow;

    // A branch: as ?: fxc flattened it, running SceneLit's taps and fallback on every fragment.
    [branch] if (i.shade.y > 0)
        color *= i.rootLight;
    else
        color = SceneLit(color, i.pos.xy, 0, i.surface.a, i.brightest, LinearDepth(i.pos.z));
    return Output(color);
}

float4 VSComposite(uint vid : SV_VertexID) : SV_Position
{
    return float4(float2((vid << 1) & 2, vid & 2) * float2(2, -2) + float2(-1, 1), 0, 1);
}

float4 PSComposite(float4 pos : SV_Position) : SV_Target
{
    return FurLayer.Load(int3(pos.xy, 0));
}

// FurHistory at 'at' (pixels) through a Catmull-Rom filter in 9 bilinear taps: bilinear alone, repeated every frame the fur
// moves, blurs it within a few frames.
float4 HistoryAt(float2 at)
{
    float2 texel1 = floor(at - 0.5) + 0.5, f = at - texel1;
    float2 w0 = f * (-0.5 + f * (1.0 - 0.5 * f)), w1 = 1.0 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2.0 - 1.5 * f)), w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 x[3] = { texel1 - 1, texel1 + w2 / w12, texel1 + 2 }, w[3] = { w0, w12, w3 };
    float2 size; // the texture's: the frame can be in a part of it
    FurHistory.GetDimensions(size.x, size.y);
    float4 sum = 0;
    [unroll] for (int k = 0; k < 9; k++)
        sum += FurHistory.SampleLevel(LinearClamp, float2(x[k % 3].x, x[k / 3].y) / size, 0) * w[k % 3].x * w[k / 3].y;
    return sum;
}

// Strands are thinner than a pixel, so their samples change with any sub-pixel movement and the tips twinkle. The fur is drawn
// after the game's own temporal AA (DLSS, TSCMAA), so the layer gets its own: blended with the last frame's result where the
// nearest fur around the pixel was then (Motion), clipped to this frame's 3x3 neighbourhood (mean +- one deviation) so what
// was hidden or uncovered leaves no trail.
float4 PSTemporal(float4 pos : SV_Position) : SV_Target
{
    int2 p = int2(pos.xy);
    float4 current = FurLayer.Load(int3(p, 0));
    if ((FurStyle & 2u) != 0u)
        current = float4(max(current.rgb, 0.0), saturate(current.a));
    if (TemporalBlend >= 1)
        return current;
    float4 sum = 0, squares = 0, lo = 1e9, hi = -1e9;
    float2 motion = 0;
    float nearestDistance = 1e30;
    [unroll] for (int k = 0; k < 9; k++)
    {
        int2 q = clamp(p + int2(k % 3 - 1, k / 3 - 1), 0, int2(ViewportSize) - 1);
        float4 c = FurLayer.Load(int3(q, 0));
        sum += c; squares += c * c; lo = min(lo, c); hi = max(hi, c);
#ifdef FUR_1X
        float d = FurDepth.Load(int3(q, 0));
        if (c.a > 0 && LinearDepth(d) < nearestDistance)
        {
            nearestDistance = LinearDepth(d);
            motion = Motion.Load(int3(q, 0));
        }
#else
        float d = FurDepth.Load(q, 0);
        if (c.a > 0 && LinearDepth(d) < nearestDistance)
        {
            nearestDistance = LinearDepth(d);
            motion = Motion.Load(q, 0);
        }
#endif
    }
    float2 at = pos.xy + motion;
    if (any(at < 0) || any(at >= ViewportSize))
        return current; // off-screen last frame
    float4 mean = sum / 9, deviation = sqrt(max(squares / 9 - mean * mean, 0));
    float4 history = clamp(HistoryAt(at), max(mean - deviation, lo), min(mean + deviation, hi));
    return lerp(history, current, TemporalBlend);
}

// Writes the nearest fur depth into the game's depth buffer where the fur is at least half opaque. Without it ReShade's
// depth effects (fake GI, AO) shade fur past the coat's silhouette as the background behind it.
float PSDepth(float4 pos : SV_Position) : SV_Depth
{
    if (FurLayer.Load(int3(pos.xy, 0)).a < 0.5)
        discard;
#ifdef FUR_1X
    return FurDepth.Load(int3(pos.xy, 0));
#else
    float nearest = FurDepth.Load(int2(pos.xy), 0);
    [unroll] for (uint k = 1; k < 8; k++)
    {
        float d = FurDepth.Load(int2(pos.xy), k);
        if (k < SampleCount && LinearDepth(d) < LinearDepth(nearest))
            nearest = d;
    }
    return nearest;
#endif
}

// ============================================================================
// Wall Fur style (rest-space multi-scale groomed pile, direct sRGB display-space
// Gouraud lighting + highlight roll-off, rank-tapered razor needles). Kept in
// separate entry points so Classic mode stays exact.
// ============================================================================
uint WallHash32(uint a)
{
    a ^= a >> 16u; a *= 0x7feb352du;
    a ^= a >> 15u; a *= 0x846ca68bu;
    return a ^ (a >> 16u);
}

float WallRand01(uint i)
{
    return float(WallHash32(i)) / 4294967296.0;
}

static const float3 WallVault = float3(-0.3617, 0.9045, -0.2261);

// Highlight roll-off in direct sRGB display space.
// lightFur == 0 (all dark dyes) keeps the dark-velvet knee/slope; high-albedo light fur uses a non-clipping filmic shoulder
// (asymptote 1.0 from knee 0.62) with stronger hue preservation so sunlit white keeps crisp 3D locks and pink stays pink.
float3 WallRollOff(float3 c, float lightFur)
{
    float top = max(c.r, max(c.g, c.b));
    float red = smoothstep(0.62, 0.84, (c.r - max(c.g, c.b)) / max(top, 0.001));
    float glare = red * max(0.0, c.r - 0.13);
    float calm = 1.0 - (glare - glare / (1.0 + 3.0 * glare)) / max(c.r, 0.001);
    c *= float3(calm, lerp(1.0, calm, 0.8), lerp(1.0, calm, 0.62));
    top = max(c.r, max(c.g, c.b));
    if (lightFur <= 0.0)
    {
        if (top < 0.6) return c;
        float3 over = max(c - 0.6, 0.0);
        float3 each = c - over + over / (1.0 + 1.7 * over);
        return lerp(each, c * (max(each.r, max(each.g, each.b)) / top), 0.5);
    }
    float knee = lerp(0.6, 0.62, lightFur);
    if (top < knee) return c;
    float slope = lerp(1.7, 1.0 / (1.0 - 0.62), lightFur);
    float3 over = max(c - knee, 0.0);
    float3 each = c - over + over / (1.0 + slope * over);
    return lerp(each, c * (max(each.r, max(each.g, each.b)) / top), lerp(0.5, 0.78, lightFur));
}

// Multi-scale rest-space wall groom field.
void WallGroomField(float3 groom, out float3 wave, out float3 curl, out float3 whorl, out float locks, out float tuft, out float3 guide, out float3 lockVec)
{
    wave = groom * 2.7 + 1.6 * sin(groom.zxy * 1.7 + groom.yzx * 0.74);
    curl = sin(wave + sin(wave.yzx * 1.7)) + 0.22 * cos(groom.yzx * 15.0 + wave.zxy);
    whorl = sin(groom * 10.0 + 2.4 * curl.zxy + wave);
    locks = dot(whorl, 0.32.xxx) + 0.32 * cos(dot(groom, float3(19.0, 9.0, 13.0)) + wave.y * 3.0);
    tuft = dot(curl, 0.33.xxx);
    guide = sin(groom.yzx * 24.0 + wave + sin(groom.zxy * 17.0));
    const float3x3 ASKEW = float3x3(
        0.675,  0.494, -0.548,
       -0.270,  0.857,  0.439,
        0.687, -0.148,  0.712);
    lockVec = sin(mul(groom, ASKEW) * 78.0 + 2.1 * guide + wave.zxy);
}

// High-albedo multiple-scattering factor: strictly 0 for dark dyes (sLuma <= 0.40: Jet Black, Soot Black, Ruby Red,
// Dalamud Red, deep navy/wine/green) so dark colours remain bit-for-bit untouched, ramping smoothly for pastels and white.
float WallLightFactor(float3 srgb)
{
    return smoothstep(0.40, 0.82, dot(srgb, Luminance));
}

// Live FFXIV dye adapted to Wall Fur's direct sRGB pile colour space.
// Dark dyes keep deep velvet crevices; light/pastel dyes use Beer-Lambert chromatic core deepening (deepens pink into
// rich rose in crevices while keeping white clean silver-white, eliminating grey/brown blotches).
float3 WallDye(float3 linearRgb, float pigment, float trim, float t, out float3 srgbOut, out float lightFur)
{
    float3 srgb = pow(saturate(linearRgb), 1.0 / 2.2);
    srgbOut = srgb;
    float sLuma = dot(srgb, Luminance);
    lightFur = WallLightFactor(srgb);

    // Dark path (fast path when lightFur == 0: zero extra ALU, dark dyes stay untouched).
    float coreFloorDark = lerp(0.26, 0.54, smoothstep(0.25, 0.85, sLuma));
    float corePowDark = lerp(1.55, 1.15, smoothstep(0.25, 0.85, sLuma));
    float3 darkCore = pow(max(srgb, 1e-4), corePowDark) * coreFloorDark;
    float glintScale = smoothstep(0.02, 0.14, max(srgb.r, max(srgb.g, srgb.b)));
    if (lightFur <= 0.0)
    {
        float3 coat = lerp(darkCore, srgb * 1.06, saturate(pigment));
        float3 warmTip1 = lerp(srgb, float3(1.0, 0.88, 0.82), 0.45);
        float3 warmTip2 = lerp(srgb, float3(1.0, 0.94, 0.88), 0.65);
        coat += warmTip1 * (0.16 * glintScale * smoothstep(0.67, 1.0, trim) * t * t);
        coat += warmTip2 * (0.28 * glintScale * smoothstep(0.97, 1.0, trim) * t);
        return coat;
    }

    // High-albedo multiple-scattering core & tip: chromatic deepening keeps pastel pink vivid and white clean silver.
    float3 lightCore = pow(max(srgb, 1e-4), 2.35) * 0.78;
    float3 core = lerp(darkCore, lightCore, lightFur);
    float3 tipCoat = lerp(srgb * 1.06, pow(max(srgb, 1e-4), 1.25) * 1.08, lightFur);
    // Keep macro lock-tonal pattern gentler on light fur so white/pastel coats do not develop dark blotches.
    float pig = lerp(saturate(pigment), lerp(0.32, 1.0, saturate(pigment)), lightFur);
    float3 coat = lerp(core, tipCoat, pig);

    float3 tipTint1 = lerp(float3(1.0, 0.88, 0.82), float3(1.0, 0.99, 0.99), lightFur);
    float3 tipTint2 = lerp(float3(1.0, 0.94, 0.88), float3(1.0, 1.0, 1.0), lightFur);
    float3 warmTip1 = lerp(srgb, tipTint1, lerp(0.45, 0.55, lightFur));
    float3 warmTip2 = lerp(srgb, tipTint2, lerp(0.65, 0.75, lightFur));
    coat += warmTip1 * (lerp(0.16, 0.11, lightFur) * glintScale * smoothstep(0.67, 1.0, trim) * t * t);
    coat += warmTip2 * (lerp(0.28, 0.18, lightFur) * glintScale * smoothstep(0.97, 1.0, trim) * t);
    return coat;
}

// Display-space pile lighting with energy-balanced multiple scattering for light fur:
// raises shadow/ambient fill while moderating directional swing & sheen so night white stays bright and sunlit white never blows out.
float3 WallLightPile(float3 coat, float3 n, float3 tangent, float3 v, float3 l, float power, float bounce, float t, float lightFur)
{
    float th = dot(tangent, normalize(l + v));
    float sheen = pow(max(0.0, 1.0 - th * th), 3.0);
    float scatter = sqrt(max(0.0, 1.0 - pow(abs(dot(tangent, l)), 2.0)));
    float rim = pow(max(0.0, 1.0 - abs(dot(n, v))), 2.0);
    float above = smoothstep(-0.85, 0.95, dot(n, WallVault));
    if (lightFur <= 0.0)
    {
        float wrap = max(0.0, 0.21 + 0.79 * dot(n, l));
        float3 lit = coat * ((0.09 + 0.085 * bounce) * (0.45 + 0.75 * above) + power * (0.13 + 0.59 * wrap + 0.43 * scatter))
                     + float3(0.008, 0.002, 0.007);
        float3 sheenCol = lerp(coat * 1.15, float3(1.0, 0.86, 0.80), 0.55);
        lit += sheenCol * power * (0.29 * sheen + 0.12 * rim) * (0.4 + 0.6 * t);
        lit += lerp(coat * 0.18, float3(0.17, 0.032, 0.046), 0.20) * rim * bounce;
        return lit;
    }

    float wrapFloor = lerp(0.21, 0.46, lightFur);
    float wrap = max(0.0, wrapFloor + (1.0 - wrapFloor) * dot(n, l));
    float ambBase = lerp(0.09, 0.34, lightFur);
    float ambVault = lerp(0.45 + 0.75 * above, 0.74 + 0.38 * above, lightFur);
    float dirFill = lerp(0.13, 0.22, lightFur);
    float dirWrap = lerp(0.59, 0.42, lightFur);
    float dirScatter = lerp(0.43, 0.34, lightFur);
    float3 lit = coat * ((ambBase + 0.085 * bounce) * ambVault + power * (dirFill + dirWrap * wrap + dirScatter * scatter))
                 + float3(0.008, 0.002, 0.007) * (1.0 - lightFur);
    float3 sheenTarget = lerp(float3(1.0, 0.86, 0.80), float3(1.0, 0.99, 1.0), lightFur);
    float3 sheenCol = lerp(coat * lerp(1.15, 1.05, lightFur), sheenTarget, lerp(0.55, 0.45, lightFur));
    lit += sheenCol * power * (lerp(0.29, 0.16, lightFur) * sheen + lerp(0.12, 0.10, lightFur) * rim) * (0.4 + 0.6 * t);
    lit += lerp(lerp(coat * 0.18, float3(0.17, 0.032, 0.046), 0.20), coat * 0.20, lightFur) * rim * bounce;
    return lit;
}

struct VsOutWall
{
    float4 pos : SV_Position;
    float4 lastClip : LASTCLIP;
    float3 wallShade : WALLSHADE; // final roll-off'd display colour when rootLit > 0, else unscaled pre-SceneLit colour
    nointerpolation uint strand : STRAND;
    nointerpolation float rootLit : ROOTLIT;
    nointerpolation float gain : GAIN;
    nointerpolation float brightest : BRIGHTEST;
    nointerpolation float lightFur : LIGHTFUR;
};

VsOutWall VSMainWall(uint vid : SV_VertexID, uint instance : SV_InstanceID)
{
    uint i = vid >> 1;
    float side = (vid & 1) ? 1.0 : -1.0;
    uint strand = VisibleStrands[instance / ChildCount], child = instance % ChildCount;
    uint uniqueId = strand * ChildCount + child;
    uint k = uniqueId * 7u + WallHash32(strand ^ (child * 2654435761u));

    float3 rootOrig = Points[strand * 4].xyz;
    float3 origTipVec = Points[strand * 4 + 3].xyz - rootOrig;
    float origLen = length(origTipVec);
    float3 nBind = origLen > 1e-5 ? origTipVec / origLen : float3(0, 1, 0);

    float3 rootModel = rootOrig;
    if (child > 0)
    {
        float3 a = normalize(cross(nBind, abs(nBind.y) < 0.9 ? float3(0, 1, 0) : float3(1, 0, 0)));
        float angle = 6.2831853 * WallRand01(k + 11u);
        rootModel += (a * cos(angle) + cross(nBind, a) * sin(angle)) * ChildSpread * sqrt(WallRand01(k + 5u));
    }

    StrandMatrix sm = StrandMatrices[strand];
    float4x4 m = float4x4(float4(sm.r0, 0), float4(sm.r1, 0), float4(sm.r2, 0), float4(sm.r3, 1));
    float3 rootWorld = mul(float4(rootModel, 1), m).xyz;
    float3 nWorld = normalize(mul(float4(nBind, 0), m).xyz);
    float4 surface = float4(f16tof32(sm.color.x), f16tof32(sm.color.x >> 16), f16tof32(sm.color.y), f16tof32(sm.color.y >> 16));

    float3 wave, curl, whorl, guide, lockVec;
    float locks, tuft;
    WallGroomField(rootModel, wave, curl, whorl, locks, tuft, guide, lockVec);

    float trim = WallRand01(k + 2u);
    float guard = smoothstep(0.86, 1.0, trim);
    float3 rand3 = float3(WallRand01(k + 3u), WallRand01(k + 4u), WallRand01(k + 5u)) - 0.5;

    float3 bend = 0.37 * curl + 0.16 * guide + 0.15 * cross(nBind, whorl) + 0.14 * rand3 - 0.105 * lockVec;
    bend += float3(0.0, -0.19, 0.065);
    bend -= nBind * dot(nBind, bend);

    float pile = (0.24 + 0.085 * abs(nWorld.y))
               * (0.64 + 0.40 * trim + 0.105 * tuft + 0.23 * guard + 0.14 * locks + 0.058 * dot(lockVec, guide))
               * WallPileScale;

    float t = i / 3.0;
    float3 pBind = rootModel + pile * t * (nBind + t * bend);
    float3 tanBind = normalize(nBind + 2.0 * t * bend);

    float3 p = mul(float4(pBind, 1), m).xyz;
    float3 tangent = normalize(mul(float4(tanBind, 0), m).xyz);
    float3 tipWorld = mul(float4(rootModel + pile * (nBind + bend), 1), m).xyz - rootWorld;
    if (Gravity > 0.0)
    {
        float3 v = p - rootWorld;
        float d = length(v);
        if (d > 1e-6)
        {
            v.y -= Gravity * d * t * 1.5;
            float vl = length(v);
            p = rootWorld + (vl > 1e-6 ? v / vl : float3(0, -1, 0)) * d;
        }
        float td = length(tipWorld);
        if (td > 1e-6)
        {
            tipWorld.y -= Gravity * td * 1.5;
            float tl = length(tipWorld);
            tipWorld = (tl > 1e-6 ? tipWorld / tl : float3(0, -1, 0)) * td;
        }
    }

    float3 toCam = CameraPos - p;
    float dist = length(toCam);
    float3 vDir = toCam / max(dist, 1e-5);
    float3 sideDir = cross(vDir, tangent);
    float sideLen = length(sideDir);
    sideDir = sideLen > 1e-5 ? sideDir / sideLen : float3(1, 0, 0);

    // Rank-tapered needle width scaled by CoverageScale (density/LOD/child compensation) and WidthScale.
    float spacing = rsqrt(457575.0 / max(CoverageScale, 0.25));
    float rank = WallRand01(k + 19u);
    float halfWidth = max(spacing * (0.34 - 0.12 * trim) * WidthScale, 0.35 * dist / ViewportSize.y);
    halfWidth *= (1.0 + 0.7 * pow(abs(dot(nWorld, vDir)), 8.0)) * (1.0 - smoothstep(0.38, 1.0, rank));
    halfWidth *= (1.0 - t * t);

    VsOutWall o;
    float3 worldPos = p + sideDir * side * halfWidth;
    o.pos = mul(float4(worldPos, 1), ViewProj);

    float4x4 last = float4x4(float4(sm.l0, 0), float4(sm.l1, 0), float4(sm.l2, 0), float4(sm.l3, 1));
    float3 lastRoot = mul(float4(rootModel, 1), last).xyz;
    float3 lastPoint = mul(float4(pBind, 1), last).xyz;
    if (Gravity > 0.0)
    {
        float3 lv = lastPoint - lastRoot;
        float ld = length(lv);
        if (ld > 1e-6)
        {
            lv.y -= Gravity * ld * t * 1.5;
            float lvl = length(lv);
            lastPoint = lastRoot + (lvl > 1e-6 ? lv / lvl : float3(0, -1, 0)) * ld;
        }
    }
    o.lastClip = mul(float4(lastPoint + worldPos - p, 1), LastViewProj);
    o.strand = uniqueId;
    o.gain = surface.a;
    o.brightest = asfloat(sm.color.z);

    float4 rootClip = mul(float4(rootWorld, 1), ViewProj);
    float3 root = float3((rootClip.xy / rootClip.w * float2(0.5, -0.5) + 0.5) * ViewportSize, rootClip.w);
    bool rootSeen = all(root.xy >= 4) && all(root.xy < ViewportSize - 4) && root.z > 0
        && !(UseSceneDepth != 0 && LinearDepth(SceneDepth.Load(int3(root.xy * DepthUvScale, 0))) < root.z - OwnSurface);
    bool smoothed = !rootSeen && UseSceneDepth != 0 && all(root.xy >= 0) && all(root.xy < ViewportSize) && root.z > 0;
    bool useScene = HasSceneColor != 0 && SceneLighting > 0;
    bool rootUsable = !useScene || rootSeen || smoothed;
    o.rootLit = rootUsable ? 1.0 : 0.0;

    float pigment = 0.47 + 0.31 * sin(wave.x * 0.5 + wave.z * 0.27) + 0.16 * tuft + 0.22 * locks;
    float3 srgb;
    float lightFur;
    float3 coat = WallDye(surface.rgb, pigment, trim, t, srgb, lightFur);
    o.lightFur = lightFur;
    float bounce = 0.5 + 0.5 * sin(p.z * 0.71 + p.x * 0.39 + sin(p.y * 0.85));
    float power = 0.95 * LightIntensity;
    float3 lit = WallLightPile(coat, nWorld, tangent, vDir, normalize(LightDir), power, bounce, t, lightFur);
    if (lightFur <= 0.0)
    {
        lit *= (0.93 + 0.16 * tuft + 0.09 * locks);
        lit *= (0.23 + 0.98 * t) * (0.76 + 0.46 * WallRand01(k + 6u));
    }
    else
    {
        float lockShade = 0.93 + 0.16 * tuft + 0.09 * locks;
        lit *= lerp(lockShade, 0.96 + 0.09 * tuft + 0.06 * locks, lightFur);
        float rootFloor = lerp(0.23, 0.56, lightFur);
        float rootSlope = lerp(0.98, 0.56, lightFur);
        float randVar = lerp(0.76 + 0.46 * WallRand01(k + 6u), 0.87 + 0.26 * WallRand01(k + 6u), lightFur);
        lit *= (rootFloor + rootSlope * t) * randVar;
        // Beer-Lambert chromatic root deepening for light pastel dyes (keeps pastel pink rich rose at roots, neutral on white).
        lit *= lerp(1.0.xxx, pow(max(srgb, 1e-4), 0.75 * (1.0 - t)), lightFur);
    }

    [branch] if (rootUsable)
    {
        float3 rootLight = 1.0;
        [branch] if (useScene)
            rootLight = SceneLit(1.0, root.xy, rootSeen ? root.z : 0, o.gain, o.brightest, root.z);
        lit *= pow(max(rootLight, 0.0), 1.0 / OutputGamma);
        o.wallShade = saturate(WallRollOff(max(lit, 0.0), lightFur));
    }
    else
    {
        // Root lies off-screen: PSMainWall applies SceneLit at the fragment's screen pixel and rolls off.
        o.wallShade = max(lit, 0.0);
    }

    float aboveRoot = root.z - LinearDepth(SceneDepth.Load(int3(root.xy * DepthUvScale, 0)));
    float4 tipClip = mul(float4(rootWorld + tipWorld, 1), ViewProj);
    float2 tipPx = (tipClip.xy / tipClip.w * float2(0.5, -0.5) + 0.5) * ViewportSize;
    float aboveTipRoot = root.z - LinearDepth(SceneDepth.Load(int3(tipPx * DepthUvScale, 0)));
    bool underItself = HasSceneColor != 0 && UseSceneDepth != 0 && SurfaceLight.SampleLevel(LinearClamp, root.xy / ViewportSize, 0).y > 0.5;
    if (HideBuried != 0 && UseSceneDepth != 0 && !underItself && all(root.xy >= 0) && all(root.xy < ViewportSize) && aboveRoot > OwnSurface && aboveRoot < 0.05 * LengthScale
        && tipClip.w > 0 && all(tipPx >= 0) && all(tipPx < ViewportSize) && aboveTipRoot > OwnSurface && aboveTipRoot < 0.05 * LengthScale)
        o.pos = 0;
    return o;
}

float4 PSMainWall(VsOutWall i, uint geometry : SV_Coverage, out uint coverage : SV_Coverage, out float2 motion : SV_Target1,
                  out uint strandId : SV_Target2) : SV_Target
{
    coverage = geometry;
    motion = MotionOf(i.lastClip, i.pos.xy);
    strandId = SeenBase + i.strand / ChildCount + 1;
    if (BehindScene(i.pos))
        discard;
    if (DebugSolid != 0)
        return float4(1, 0, 1, 1);
    [branch] if (i.rootLit > 0)
        return float4(i.wallShade, 1.0);
    float3 sceneLin = SceneLit(1.0, i.pos.xy, 0, i.gain, i.brightest, LinearDepth(i.pos.z));
    return float4(saturate(WallRollOff(max(i.wallShade * pow(max(sceneLin, 0.0), 1.0 / OutputGamma), 0.0), i.lightFur)), 1.0);
}

struct UnderOutWall
{
    float4 pos : SV_Position;
    float3 world : WORLDPOS;
    float3 normal : NORMAL;
    nointerpolation uint material : MATERIAL;
    float2 uv : TEXCOORD;
    float4 lastClip : LASTCLIP;
    float3 restPos : RESTPOS;
};

UnderOutWall VSUnderWall(uint vid : SV_VertexID)
{
    MeshVertex v = MeshVertices[vid];
    float4x4 m = SkinMatrix(MeshSkins[vid], 0);
    UnderOutWall o;
    o.world = mul(float4(v.position, 1), m).xyz;
    o.lastClip = mul(float4(mul(float4(v.position, 1), SkinMatrix(MeshSkins[vid], MaxBones)).xyz, 1), LastViewProj);
    o.normal = mul(float4(v.normal, 0), m).xyz;
    o.pos = mul(float4(o.world, 1), ViewProj);
    uint2 surface = MeshSurfaces[vid];
    o.material = surface.x;
    o.uv = UnpackUv(surface.y);
    o.restPos = v.position;
    return o;
}

float4 PSUnderWall(UnderOutWall i, out float2 motion : SV_Target1, out uint strandId : SV_Target2) : SV_Target
{
    motion = MotionOf(i.lastClip, i.pos.xy);
    strandId = 0;
    if (BehindScene(i.pos))
        discard;
    float3 n = normalize(i.normal);
    float3 v = normalize(CameraPos - i.world);
    if (dot(n, v) < 0) n = -n;
    float brightest;
    float4 surface = SurfaceColor(i.material, i.uv, ddx(i.uv), ddy(i.uv), true, brightest);
    float3 wave, curl, whorl, guide, lockVec;
    float locks, tuft;
    WallGroomField(i.restPos, wave, curl, whorl, locks, tuft, guide, lockVec);
    float pigment = 0.47 + 0.31 * sin(wave.x * 0.5 + wave.z * 0.27) + 0.16 * tuft + 0.22 * locks;
    float3 srgb;
    float lightFur;
    float3 coat = WallDye(surface.rgb, pigment, 0.25, 0.25, srgb, lightFur);
    float bounce = 0.5 + 0.5 * sin(i.world.z * 0.71 + i.world.x * 0.39 + sin(i.world.y * 0.85));
    float power = 0.95 * LightIntensity;
    float3 lit = WallLightPile(coat, n, n, v, normalize(LightDir), power, bounce, 0.25, lightFur);
    if (lightFur <= 0.0)
    {
        lit *= 0.50 * (0.93 + 0.16 * tuft + 0.09 * locks);
    }
    else
    {
        float lockShade = 0.93 + 0.16 * tuft + 0.09 * locks;
        lit *= lerp(0.50 * lockShade, 0.78 * (0.96 + 0.09 * tuft + 0.06 * locks), lightFur);
        lit *= lerp(1.0.xxx, pow(max(srgb, 1e-4), 0.65), lightFur);
    }
    float3 sceneLin = SceneLit(1.0, i.pos.xy, LinearDepth(i.pos.z), surface.a, brightest, LinearDepth(i.pos.z));
    lit *= pow(max(sceneLin, 0.0), 1.0 / OutputGamma);
    return float4(saturate(WallRollOff(max(lit, 0.0), lightFur)), 1.0);
}
