using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using Xunit;
using static TerraFX.Interop.DirectX.D3D_SHADER_INPUT_TYPE;

namespace FurRenderer.Tests;

// Compiles every entry point of Fur.hlsl (as the plugin does) and reflects its bindings. Two things mirror the shader by hand:
// the slots Renderer's SavedState restores around the fur pass, and the element sizes the C# side gives the structured buffers.
public unsafe class ShaderBindingTests
{
    private static readonly Assembly Plugin = Assembly.Load("FurRenderer");
    private static readonly Type Renderer = Plugin.GetType("FurRenderer.Renderer", throwOnError: true)!;
    private static readonly Lazy<List<Binding>> Bindings = new(Reflect);

    private readonly record struct Binding(string Entry, string Name, char Kind, int First, int Count, int Stride, bool Structured);

    // Structured buffers the C# side fills, by their name in Fur.hlsl: the element size it creates them with.
    private static readonly Dictionary<string, int> Strides = new()
    {
        ["Points"] = Size("FurRenderer.StrandPoint"),
        ["Skins"] = Size("FurRenderer.StrandSkin"),
        ["MeshSkins"] = Size("FurRenderer.StrandSkin"),
        ["MeshVertices"] = Size("FurRenderer.MeshVertex"),
        ["StrandSurfaces"] = Size("FurRenderer.StrandSurface"),
        ["MeshSurfaces"] = Size("FurRenderer.StrandSurface"),
        ["StrandMatrices"] = Constant("StrandMatrixStride"),
        ["StrandMatricesOut"] = Constant("StrandMatrixStride"),
        ["Bones"] = Marshal.SizeOf<Vector4>(),
    };

    [Fact]
    public void Every_binding_lies_in_the_slots_SavedState_restores()
    {
        var saved = (Dictionary<string, (int First, int End)>)Renderer.GetField("SavedSlots", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var entries = Bindings.Value.Select(b => b.Entry).ToHashSet();
        foreach (var wallEntry in new[] { "VSMainWall", "PSMainWall", "VSUnderWall", "PSUnderWall" })
            Assert.Contains(wallEntry, entries);
        var problems = Bindings.Value
            .Where(b => !saved.TryGetValue($"{b.Entry[..2]} {b.Kind}", out var r) || b.First < r.First || b.First + b.Count > r.End)
            .Select(b => $"{b.Entry}: {b.Name} at {b.Kind}{b.First} (x{b.Count}) is outside SavedSlots[\"{b.Entry[..2]} {b.Kind}\"]")
            .ToList();
        Assert.Empty(problems);
    }

    [Fact]
    public void Structured_buffers_have_the_CSharp_element_size()
    {
        var structured = Bindings.Value.Where(b => b.Structured).ToList();
        var unmapped = structured.Where(b => !Strides.ContainsKey(b.Name) && b.Stride != sizeof(uint))
            .Select(b => $"{b.Entry}: {b.Name} ({b.Stride} bytes) is a structured buffer missing from Strides").ToList();
        Assert.Empty(unmapped);
        var used = structured.Where(b => Strides.ContainsKey(b.Name)).ToList();
        Assert.Empty(used.Where(b => b.Stride != Strides[b.Name]).Select(b => $"{b.Entry}: {b.Name} is {b.Stride} bytes in Fur.hlsl, {Strides[b.Name]} in C#"));
        Assert.Equal(Strides.Keys.Order(), used.Select(b => b.Name).Distinct().Order()); // each mapped buffer is still in the shader
    }

    private static List<Binding> Reflect()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fur.hlsl"));
        var code = (Dictionary<string, byte[]>)Renderer.GetMethod("CompileShaders")!.Invoke(null, [source, "Fur.hlsl"])!;
        var bindings = new List<Binding>();
        foreach (var (entry, bytecode) in code)
        {
            ID3D11ShaderReflection* reflection = null;
            fixed (byte* b = bytecode)
                Assert.True(DirectX.D3DReflect(b, (nuint)bytecode.Length, TerraFX.Interop.Windows.Windows.__uuidof<ID3D11ShaderReflection>(), (void**)&reflection).SUCCEEDED, $"D3DReflect({entry})");
            try
            {
                D3D11_SHADER_DESC desc;
                reflection->GetDesc(&desc);
                for (var i = 0u; i < desc.BoundResources; i++)
                {
                    D3D11_SHADER_INPUT_BIND_DESC bind;
                    reflection->GetResourceBindingDesc(i, &bind);
                    var kind = bind.Type switch
                    {
                        D3D_SIT_CBUFFER => 'b',
                        D3D_SIT_SAMPLER => 's',
                        D3D_SIT_TBUFFER or D3D_SIT_TEXTURE or D3D_SIT_STRUCTURED or D3D_SIT_BYTEADDRESS => 't',
                        _ => 'u',
                    };
                    var isStructured = bind.Type is D3D_SIT_STRUCTURED or D3D_SIT_UAV_RWSTRUCTURED;
                    // For a structured buffer the reflection reports its element size in NumSamples.
                    bindings.Add(new Binding(entry, Marshal.PtrToStringAnsi((nint)bind.Name)!, kind, (int)bind.BindPoint, (int)bind.BindCount, (int)bind.NumSamples, isStructured));
                }
            }
            finally
            {
                reflection->Release();
            }
        }
        return bindings;
    }

    private static int Size(string type) => Marshal.SizeOf(Plugin.GetType(type, throwOnError: true)!);

    private static int Constant(string name) => (int)Renderer.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
}
