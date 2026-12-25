using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NeuroStitch.Features;

/// <summary>
/// Draws the same picture as <see cref="MeshRasterizer"/>, but on the graphics card. The posed corners go to the card, the card
/// colors every dot the same way, and the finished picture and its depths come back. So everything around it stays as it is.
/// It has its own connection to the card, apart from the one of the game, so the two can not disturb each other.
/// If anything goes wrong it is switched off for good, and the processor draws as before.
/// </summary>
public static unsafe class GpuRasterizer
{
    /// <summary>One corner, as the card gets it. Extra is which way it faces, its place on an eye, or its own color.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Corner
    {
        public Vector3 Position;
        public Vector2 Place;
        public Vector3 Extra;
        public Vector3 Tone;
        public float Light;
        public Vector3 Mark;
    }

    /// <summary>How the triangles of a run get their color. The numbers are used in the program of the card too.</summary>
    public enum Kind
    {
        Painted,
        Eye,
        Thin,
        Toned,
        Grey,
        Colored,
    }

    /// <summary>Triangles after each other that are drawn the same way.</summary>
    public record struct Run(Kind Kind, int Start, int Count, int BaseCorner, Paint? Paint, SeeThrough? Thin, Vector3 Tint, float Dark, bool Round, bool Fur, bool Lines, bool Toned, bool Marked = false);

    /// <summary>Which triangles are drawn, and how. Once drawn it stays on the card, so give a new one, or raise the version, when it changes.</summary>
    public sealed class Plan
    {
        public int[] Indices = [];
        public int Count;
        public int Version;
        public readonly List<Run> Runs = [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Settings
    {
        public float Width, Height, Fine;
        public int Kind;
        public Vector3 Tint;
        public float Dark;
        public float TextureWidth, TextureHeight;
        public int Sizes;
        public int Round;
        public int Fur, Lines, Glows, Toned;
        public int Marked;
    }

    private const int Range = 1 << 17;
    private static readonly object Lock = new();

    private static ID3D11Device* _device;
    private static ID3D11DeviceContext* _context;
    private static ID3D11VertexShader* _vertex, _wholeVertex;
    private static ID3D11GeometryShader* _geometry;
    private static ID3D11PixelShader* _pixel, _shrink;
    private static ID3D11InputLayout* _layout;
    private static ID3D11Buffer* _corners, _indices, _settings;
    private static int _cornerRoom, _indexRoom;

    // The triangles that are on the card now. Weakly held, as they belong to who draws.
    private static readonly WeakReference<Plan?> Kept = new(null);
    private static int _keptVersion;

    // The caller is writing its corners. What goes wrong there is not the fault of the card.
    private static bool _filling;
    private static ID3D11RasterizerState* _bothSides;
    private static ID3D11DepthStencilState* _nearest, _noDepth;
    private static ID3D11SamplerState* _blend, _point, _clamp;

    // The picture while it is drawn (with more dots), the finished one, and the copies the processor can read.
    private static Target _color, _depth, _smallColor, _smallDepth, _readColor, _readDepth;
    private static ID3D11DepthStencilView* _nearness;
    private static ID3D11Texture2D* _nearnessTexture;
    private static int _width, _height, _fine;

    // Textures already on the card. Weakly held: when a look is gone, its textures are not kept alive by being on the card.
    private static readonly ConditionalWeakTable<object, Loaded> Textures = new();
    private static Timer? _cleaner;
    private static long _usedAt;

    /// <summary>Whether the user wants it.</summary>
    public static volatile bool Wanted;

    /// <summary>Why it was switched off. Null as long as it works.</summary>
    public static volatile string? Failure;

    /// <summary>Told once when it stops working, for the log.</summary>
    public static Action<Exception>? Failed;

    public static bool Usable
        => Wanted && Failure == null;

    private struct Target
    {
        public ID3D11Texture2D* Texture;
        public ID3D11RenderTargetView* Draw;
        public ID3D11ShaderResourceView* Read;

        public void Release()
        {
            if (Draw != null)
                Draw->Release();
            if (Read != null)
                Read->Release();
            if (Texture != null)
                Texture->Release();
            this = default;
        }
    }

    private sealed class Loaded
    {
        public nint First, Second, Third;

        public void Release()
        {
            foreach (var view in (ReadOnlySpan<nint>)[First, Second, Third])
            {
                if (view != 0)
                    ((ID3D11ShaderResourceView*)view)->Release();
            }

            (First, Second, Third) = (0, 0, 0);
        }

        // Once the surface it belongs to is gone.
        ~Loaded()
            => Release();
    }

    /// <summary>
    /// Draws the runs and puts the picture and its depths into the two arrays, each of width times height.
    /// False if the card can not do it, and then the processor has to.
    /// </summary>
    /// <param name="cornerCount">How many corners all models have together.</param>
    /// <param name="fill">Writes all corners to the place it gets, already in dots of the large picture. That is memory of the card: only write, never read.</param>
    /// <param name="depths">Null if nobody needs them.</param>
    public static bool Draw(int width, int height, int fine, int cornerCount, Action<nint> fill, Plan plan, uint[] pixels, float[]? depths)
    {
        lock (Lock)
        {
            if (!Usable)
                return false;

            try
            {
                Start();
                Resize(width, height, fine);
                Upload(cornerCount, fill, plan);
                DrawRuns(plan.Runs);
                if (fine > 1)
                    MakeSmaller();
                ReadBack(pixels, depths);
                _usedAt = Environment.TickCount64;
                return true;
            }
            catch (Exception e) when (!_filling)
            {
                Failure = e.Message;
                Release();
                Failed?.Invoke(e);
                return false;
            }
            finally
            {
                _filling = false;
            }
        }
    }

    /// <summary>Gives back everything on the card. It starts again by itself if something is drawn later.</summary>
    public static void Stop()
    {
        lock (Lock)
            Release();
    }

    private static void Check(HRESULT result, string what)
    {
        if (result.FAILED)
            throw new InvalidOperationException($"The graphics card could not {what} (0x{result.Value:X8}).");
    }

    /// <summary>Opens the card and builds everything that stays the same from picture to picture. Only the first time.</summary>
    private static void Start()
    {
        if (_device != null)
            return;

        fixed (ID3D11Device** device = &_device)
        fixed (ID3D11DeviceContext** context = &_context)
        {
            D3D_FEATURE_LEVEL level;
            Check(DirectX.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, default, 0, null, 0, D3D11.D3D11_SDK_VERSION, device, &level, context),
                "be opened");
        }

        ID3DBlob* code = Compile("Corners", "vs_5_0");
        fixed (ID3D11VertexShader** shader = &_vertex)
            Check(_device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), null, shader), "take the program for corners");
        var names = new[] { "POSITION", "PLACE", "EXTRA", "TONE", "LIGHT", "MARK" };
        var formats = new[] { DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT };
        var offsets = new uint[] { 0, 12, 20, 32, 44, 48 };
        var parts = stackalloc D3D11_INPUT_ELEMENT_DESC[6];
        var texts = new nint[6];
        try
        {
            for (var i = 0; i < 6; i++)
            {
                texts[i] = Marshal.StringToHGlobalAnsi(names[i]);
                parts[i] = new D3D11_INPUT_ELEMENT_DESC { SemanticName = (sbyte*)texts[i], Format = formats[i], AlignedByteOffset = offsets[i] };
            }

            fixed (ID3D11InputLayout** layout = &_layout)
                Check(_device->CreateInputLayout(parts, 6, code->GetBufferPointer(), code->GetBufferSize(), layout), "read the corners");
        }
        finally
        {
            foreach (var text in texts)
                Marshal.FreeHGlobal(text);
            code->Release();
        }

        code = Compile("Triangles", "gs_5_0");
        fixed (ID3D11GeometryShader** shader = &_geometry)
            Check(_device->CreateGeometryShader(code->GetBufferPointer(), code->GetBufferSize(), null, shader), "take the program for triangles");
        code->Release();
        code = Compile("Dots", "ps_5_0");
        fixed (ID3D11PixelShader** shader = &_pixel)
            Check(_device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, shader), "take the program for dots");
        code->Release();
        code = Compile("Whole", "vs_5_0");
        fixed (ID3D11VertexShader** shader = &_wholeVertex)
            Check(_device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), null, shader), "take the program for the whole picture");
        code->Release();
        code = Compile("Smaller", "ps_5_0");
        fixed (ID3D11PixelShader** shader = &_shrink)
            Check(_device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), null, shader), "take the program for making smaller");
        code->Release();

        var constants = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)((sizeof(Settings) + 15) / 16 * 16), Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        fixed (ID3D11Buffer** buffer = &_settings)
            Check(_device->CreateBuffer(&constants, null, buffer), "make room for settings");

        var both = new D3D11_RASTERIZER_DESC { FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = true };
        fixed (ID3D11RasterizerState** state = &_bothSides)
            Check(_device->CreateRasterizerState(&both, state), "draw both sides");
        var nearest = new D3D11_DEPTH_STENCIL_DESC { DepthEnable = true, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL, DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER };
        fixed (ID3D11DepthStencilState** state = &_nearest)
            Check(_device->CreateDepthStencilState(&nearest, state), "keep the nearest surface");
        var none = new D3D11_DEPTH_STENCIL_DESC();
        fixed (ID3D11DepthStencilState** state = &_noDepth)
            Check(_device->CreateDepthStencilState(&none, state), "draw without depth");
        _blend = Sampler(D3D11_FILTER.D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP);
        _point = Sampler(D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP);
        _clamp = Sampler(D3D11_FILTER.D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT, D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP);
        _cleaner = new Timer(_ => Clean(), null, 10000, 10000);
    }

    private static ID3D11SamplerState* Sampler(D3D11_FILTER filter, D3D11_TEXTURE_ADDRESS_MODE edge)
    {
        var wanted = new D3D11_SAMPLER_DESC { Filter = filter, AddressU = edge, AddressV = edge, AddressW = edge, MaxLOD = 100f };
        ID3D11SamplerState* sampler;
        Check(_device->CreateSamplerState(&wanted, &sampler), "read textures");
        return sampler;
    }

    /// <summary>Builds one of the programs for the card from the text at the end of this file.</summary>
    private static ID3DBlob* Compile(string entry, string target)
    {
        var source = System.Text.Encoding.ASCII.GetBytes(Program);
        var name = System.Text.Encoding.ASCII.GetBytes(entry + "\0");
        var model = System.Text.Encoding.ASCII.GetBytes(target + "\0");
        ID3DBlob* code = null, errors = null;
        HRESULT result;
        fixed (byte* s = source)
        fixed (byte* e = name)
        fixed (byte* t = model)
            result = DirectX.D3DCompile(s, (nuint)source.Length, null, null, null, (sbyte*)e, (sbyte*)t, 0, 0, &code, &errors);
        var said = errors == null ? string.Empty : Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer()) ?? string.Empty;
        if (errors != null)
            errors->Release();
        if (result.FAILED)
            throw new InvalidOperationException($"The program \"{entry}\" for the graphics card could not be built: {said}");
        return code;
    }

    /// <summary>A picture on the card: one to draw into, or one the processor can read back.</summary>
    private static Target Texture(int width, int height, DXGI_FORMAT format, bool isRead)
    {
        var wanted = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = format, SampleDesc = new DXGI_SAMPLE_DESC(1, 0),
            Usage = isRead ? D3D11_USAGE.D3D11_USAGE_STAGING : D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = isRead ? 0 : (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
            CPUAccessFlags = isRead ? (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ : 0,
        };
        var target = new Target();
        Check(_device->CreateTexture2D(&wanted, null, &target.Texture), "make a picture");
        if (!isRead)
        {
            Check(_device->CreateRenderTargetView((ID3D11Resource*)target.Texture, null, &target.Draw), "draw into a picture");
            Check(_device->CreateShaderResourceView((ID3D11Resource*)target.Texture, null, &target.Read), "read a picture");
        }

        return target;
    }

    /// <summary>Makes the pictures again when the view has another size.</summary>
    private static void Resize(int width, int height, int fine)
    {
        if (width == _width && height == _height && fine == _fine)
            return;

        ReleaseTargets();
        _color = Texture(width * fine, height * fine, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, false);
        _depth = Texture(width * fine, height * fine, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, false);
        if (fine > 1)
        {
            _smallColor = Texture(width, height, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, false);
            _smallDepth = Texture(width, height, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, false);
        }

        _readColor = Texture(width, height, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, true);
        _readDepth = Texture(width, height, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, true);
        var wanted = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)(width * fine), Height = (uint)(height * fine), MipLevels = 1, ArraySize = 1, Format = DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0), BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL,
        };
        fixed (ID3D11Texture2D** texture = &_nearnessTexture)
            Check(_device->CreateTexture2D(&wanted, null, texture), "make room for depths");
        fixed (ID3D11DepthStencilView** view = &_nearness)
            Check(_device->CreateDepthStencilView((ID3D11Resource*)_nearnessTexture, null, view), "keep depths");
        (_width, _height, _fine) = (width, height, fine);
    }

    private static void Fill(ID3D11Buffer* buffer, void* from, long bytes)
    {
        D3D11_MAPPED_SUBRESOURCE to;
        Check(_context->Map((ID3D11Resource*)buffer, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &to), "take new data");
        Buffer.MemoryCopy(from, to.pData, bytes, bytes);
        _context->Unmap((ID3D11Resource*)buffer, 0);
    }

    /// <summary>Makes a buffer larger when a model no longer fits. With room to spare, so it does not happen often.</summary>
    private static void Grow(ref ID3D11Buffer* buffer, ref int room, int count, int size, D3D11_BIND_FLAG use)
    {
        if (count <= room && buffer != null)
            return;

        if (buffer != null)
            buffer->Release();
        buffer = null;
        room = count + count / 4 + 1024;
        var wanted = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)(room * size), Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC, BindFlags = (uint)use,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
        };
        ID3D11Buffer* made;
        Check(_device->CreateBuffer(&wanted, null, &made), "make room for a model");
        buffer = made;
    }

    /// <summary>Lets the caller write the corners, and takes over the triangles if those are not on the card yet.</summary>
    private static void Upload(int cornerCount, Action<nint> fill, Plan plan)
    {
        Grow(ref _corners, ref _cornerRoom, cornerCount, sizeof(Corner), D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER);
        D3D11_MAPPED_SUBRESOURCE to;
        Check(_context->Map((ID3D11Resource*)_corners, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &to), "take new data");
        try
        {
            _filling = true;
            fill((nint)to.pData);
            _filling = false;
        }
        finally
        {
            _context->Unmap((ID3D11Resource*)_corners, 0);
        }

        if (_indices != null && Kept.TryGetTarget(out var kept) && kept == plan && _keptVersion == plan.Version)
            return;

        Kept.SetTarget(null);
        Grow(ref _indices, ref _indexRoom, plan.Count, sizeof(int), D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER);
        fixed (int* from = plan.Indices)
            Fill(_indices, from, (long)plan.Count * sizeof(int));
        Kept.SetTarget(plan);
        _keptVersion = plan.Version;
    }

    /// <summary>Puts a texture on the card with all its smaller sizes.</summary>
    private static ID3D11ShaderResourceView* Mipped(int width, int height, DXGI_FORMAT format, int bytes, IReadOnlyList<Array> levels)
    {
        var wanted = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = (uint)levels.Count, ArraySize = 1, Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC(1, 0), Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE, BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        var data = stackalloc D3D11_SUBRESOURCE_DATA[levels.Count];
        var pins = new GCHandle[levels.Count];
        try
        {
            for (var i = 0; i < levels.Count; i++)
            {
                pins[i] = GCHandle.Alloc(levels[i], GCHandleType.Pinned);
                data[i] = new D3D11_SUBRESOURCE_DATA { pSysMem = (void*)pins[i].AddrOfPinnedObject(), SysMemPitch = (uint)(Math.Max(1, width >> i) * bytes) };
            }

            ID3D11Texture2D* texture;
            Check(_device->CreateTexture2D(&wanted, data, &texture), "take a texture");
            ID3D11ShaderResourceView* view;
            var result = _device->CreateShaderResourceView((ID3D11Resource*)texture, null, &view);
            texture->Release();
            Check(result, "read a texture");
            return view;
        }
        finally
        {
            foreach (var pin in pins)
            {
                if (pin.IsAllocated)
                    pin.Free();
            }
        }
    }

    /// <summary>Puts a surface or the see-through of a texture on the card, once.</summary>
    private static Loaded Load(object source)
    {
        if (!Textures.TryGetValue(source, out var loaded))
        {
            loaded = new Loaded();
            Textures.Add(source, loaded);
            if (source is Paint paint)
            {
                var (width, height) = paint.LargestSize;
                loaded.First = (nint)Mipped(width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 4, paint.ColorLevels);
                loaded.Second = (nint)Mipped(width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 4, paint.DetailLevels);
                if (paint.GlowLevels.Count > 0)
                    loaded.Third = (nint)Mipped(width, height, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 4, paint.GlowLevels);
            }
            else if (source is SeeThrough thin)
            {
                var (width, height) = thin.LargestSize;
                loaded.First = (nint)Mipped(width, height, DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, 1, thin.ShownLevels);
                loaded.Second = (nint)Mipped(width, height, DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, 1, thin.LineLevels);
            }
        }

        return loaded;
    }

    /// <summary>Draws all triangles, run by run, keeping the nearest surface at every dot.</summary>
    private static void DrawRuns(List<Run> runs)
    {
        var views = stackalloc ID3D11ShaderResourceView*[5];
        for (var i = 0; i < 5; i++)
            views[i] = null;
        _context->PSSetShaderResources(0, 5, views);

        var targets = stackalloc ID3D11RenderTargetView*[2];
        targets[0] = _color.Draw;
        targets[1] = _depth.Draw;
        var empty = stackalloc float[4];
        empty[0] = empty[1] = empty[2] = empty[3] = 0f;
        _context->ClearRenderTargetView(_color.Draw, empty);
        empty[0] = -float.MaxValue;
        _context->ClearRenderTargetView(_depth.Draw, empty);
        _context->ClearDepthStencilView(_nearness, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0f, 0);
        _context->OMSetRenderTargets(2, targets, _nearness);
        _context->OMSetDepthStencilState(_nearest, 0);
        var area = new D3D11_VIEWPORT { Width = _width * _fine, Height = _height * _fine, MaxDepth = 1f };
        _context->RSSetViewports(1, &area);
        _context->RSSetState(_bothSides);

        var stride = (uint)sizeof(Corner);
        uint offset = 0;
        var corners = _corners;
        var settings = _settings;
        _context->IASetInputLayout(_layout);
        _context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        _context->IASetVertexBuffers(0, 1, &corners, &stride, &offset);
        _context->IASetIndexBuffer(_indices, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, 0);
        _context->VSSetShader(_vertex, null, 0);
        _context->GSSetShader(_geometry, null, 0);
        _context->PSSetShader(_pixel, null, 0);
        _context->VSSetConstantBuffers(0, 1, &settings);
        _context->GSSetConstantBuffers(0, 1, &settings);
        _context->PSSetConstantBuffers(0, 1, &settings);
        var samplers = stackalloc ID3D11SamplerState*[3];
        samplers[0] = _blend;
        samplers[1] = _point;
        samplers[2] = _clamp;
        _context->PSSetSamplers(0, 3, samplers);

        foreach (var run in runs)
        {
            var set = new Settings
            {
                Width = _width * _fine, Height = _height * _fine, Fine = _fine, Kind = (int)run.Kind, Tint = run.Tint, Dark = run.Dark,
                Round = run.Round ? 1 : 0, Fur = run.Fur ? 1 : 0, Lines = run.Lines ? 1 : 0, Toned = run.Toned ? 1 : 0, Marked = run.Marked ? 1 : 0,
            };
            object? source = run.Kind == Kind.Painted ? run.Paint : run.Kind == Kind.Thin ? run.Thin : null;
            if (source != null)
            {
                var loaded = Load(source);
                if (source is Paint paint)
                {
                    var (width, height) = paint.LargestSize;
                    (set.TextureWidth, set.TextureHeight, set.Sizes, set.Glows) = (width, height, paint.ColorLevels.Count, loaded.Third != 0 ? 1 : 0);
                    views[0] = (ID3D11ShaderResourceView*)loaded.First;
                    views[1] = (ID3D11ShaderResourceView*)loaded.Second;
                    views[2] = (ID3D11ShaderResourceView*)loaded.Third;
                    _context->PSSetShaderResources(0, 3, views);
                }
                else
                {
                    var thin = (SeeThrough)source;
                    var (width, height) = thin.LargestSize;
                    (set.TextureWidth, set.TextureHeight, set.Sizes) = (width, height, thin.ShownLevels.Count);
                    views[3] = (ID3D11ShaderResourceView*)loaded.First;
                    views[4] = (ID3D11ShaderResourceView*)loaded.Second;
                    _context->PSSetShaderResources(3, 2, views + 3);
                }
            }

            Fill(_settings, &set, sizeof(Settings));
            _context->DrawIndexed((uint)run.Count, (uint)run.Start, run.BaseCorner);
        }
    }

    /// <summary>Makes one pixel of every four dots, on the card.</summary>
    private static void MakeSmaller()
    {
        var targets = stackalloc ID3D11RenderTargetView*[2];
        targets[0] = _smallColor.Draw;
        targets[1] = _smallDepth.Draw;
        _context->OMSetRenderTargets(2, targets, null);
        _context->OMSetDepthStencilState(_noDepth, 0);
        var area = new D3D11_VIEWPORT { Width = _width, Height = _height, MaxDepth = 1f };
        _context->RSSetViewports(1, &area);
        _context->IASetInputLayout(null);
        _context->VSSetShader(_wholeVertex, null, 0);
        _context->GSSetShader(null, null, 0);
        _context->PSSetShader(_shrink, null, 0);
        var views = stackalloc ID3D11ShaderResourceView*[2];
        views[0] = _color.Read;
        views[1] = _depth.Read;
        _context->PSSetShaderResources(5, 2, views);
        _context->Draw(3, 0);
        views[0] = views[1] = null;
        _context->PSSetShaderResources(5, 2, views);
    }

    /// <summary>Gets the finished picture back from the card, and its depths if somebody needs those.</summary>
    private static void ReadBack(uint[] pixels, float[]? depths)
    {
        _context->OMSetRenderTargets(0, null, null);
        _context->CopyResource((ID3D11Resource*)_readColor.Texture, (ID3D11Resource*)(_fine > 1 ? _smallColor : _color).Texture);
        if (depths != null)
            _context->CopyResource((ID3D11Resource*)_readDepth.Texture, (ID3D11Resource*)(_fine > 1 ? _smallDepth : _depth).Texture);
        fixed (uint* to = pixels)
            Copy(_readColor.Texture, (byte*)to);
        if (depths == null)
            return;

        fixed (float* to = depths)
            Copy(_readDepth.Texture, (byte*)to);
    }

    private static void Copy(ID3D11Texture2D* from, byte* to)
    {
        D3D11_MAPPED_SUBRESOURCE map;
        Check(_context->Map((ID3D11Resource*)from, 0, D3D11_MAP.D3D11_MAP_READ, 0, &map), "give back the picture");
        var row = _width * 4L;
        for (var y = 0; y < _height; y++)
            Buffer.MemoryCopy((byte*)map.pData + y * (long)map.RowPitch, to + y * row, row, row);
        _context->Unmap((ID3D11Resource*)from, 0);
    }

    /// <summary>Nobody has drawn for a minute: everything on the card is given back.</summary>
    private static void Clean()
    {
        lock (Lock)
        {
            if (_device != null && Environment.TickCount64 - _usedAt > 60000)
                Release();
        }
    }

    /// <summary>Gives back the pictures, such as when the size changes.</summary>
    private static void ReleaseTargets()
    {
        _color.Release();
        _depth.Release();
        _smallColor.Release();
        _smallDepth.Release();
        _readColor.Release();
        _readDepth.Release();
        if (_nearness != null)
            _nearness->Release();
        if (_nearnessTexture != null)
            _nearnessTexture->Release();
        _nearness = null;
        _nearnessTexture = null;
        (_width, _height, _fine) = (0, 0, 0);
    }

    private static void Release<T>(ref T* thing) where T : unmanaged, IUnknown.Interface
    {
        if (thing != null)
            thing->Release();
        thing = null;
    }

    /// <summary>Gives back everything on the card and closes it.</summary>
    private static void Release()
    {
        _cleaner?.Dispose();
        _cleaner = null;
        foreach (var (_, loaded) in Textures)
            loaded.Release();
        Textures.Clear();
        ReleaseTargets();
        Release(ref _corners);
        Release(ref _indices);
        Kept.SetTarget(null);
        Release(ref _settings);
        (_cornerRoom, _indexRoom) = (0, 0);
        Release(ref _vertex);
        Release(ref _wholeVertex);
        Release(ref _geometry);
        Release(ref _pixel);
        Release(ref _shrink);
        Release(ref _layout);
        Release(ref _bothSides);
        Release(ref _nearest);
        Release(ref _noDepth);
        Release(ref _blend);
        Release(ref _point);
        Release(ref _clamp);
        Release(ref _context);
        Release(ref _device);
    }

    // The program of the card. It does the same sums as MeshRasterizer, so both pictures look alike. Change them together.
    private static readonly string Program = $$"""
        cbuffer Settings : register(b0)
        {
            float2 Size; float Fine; int Kind;
            float3 Tint; float Dark;
            float2 TextureSize; int Sizes; int Round;
            int Fur; int Lines; int Glows; int Toned;
            int Marked;
        };

        Texture2D Colors : register(t0);
        Texture2D Details : register(t1);
        Texture2D Glow : register(t2);
        Texture2D Shown : register(t3);
        Texture2D Strands : register(t4);
        Texture2D<uint> Large : register(t5);
        Texture2D<float> LargeDepth : register(t6);
        SamplerState Blend : register(s0);
        SamplerState Nearest : register(s1);
        SamplerState Edge : register(s2);

        struct Corner { float3 position : POSITION; float2 place : PLACE; float3 extra : EXTRA; float3 tone : TONE; float light : LIGHT; float3 mark : MARK; };
        struct Point
        {
            float4 where : SV_Position; float3 at : AT; float2 place : PLACE; float3 extra : EXTRA; float3 tone : TONE; float light : LIGHT; float3 mark : MARK;
        };
        struct Dot
        {
            float4 where : SV_Position; float2 place : PLACE; float3 extra : EXTRA; float3 tone : TONE; float light : LIGHT;
            float depth : DEPTHAT; float3 weights : WEIGHTS;
            nointerpolation float3 sideways : SIDEWAYS; nointerpolation float3 down : DOWN; nointerpolation float3 tall : TALL;
            nointerpolation float even : FLAT; nointerpolation int size : SIZE; nointerpolation int lines : LINES; nointerpolation float3 mark : MARK;
        };

        Point Corners(Corner c)
        {
            Point p;
            p.where = float4(c.position.x / Size.x * 2 - 1, 1 - c.position.y / Size.y * 2, c.position.z / {{Range * 2}}.0 + 0.5, 1);
            p.at = c.position; p.place = c.place; p.extra = c.extra; p.tone = c.tone; p.light = c.light; p.mark = c.mark;
            return p;
        }

        [maxvertexcount(3)]
        void Triangles(triangle Point t[3], inout TriangleStream<Dot> into)
        {
            float3 ab = t[1].at - t[0].at, ac = t[2].at - t[0].at;
            float3 normal = cross(ab, ac);
            if (!(abs(normal.z) > 1e-6))
                return;

            float3 sideways = 0, down = 0, tall = 0;
            float turned = 1;
            int size = 0, lines = 0;
            float2 ub = t[1].place - t[0].place, uc = t[2].place - t[0].place;
            if (Kind == 0 || Kind == 2)
            {
                float texels = abs(ub.x * uc.y - ub.y * uc.x) * TextureSize.x * TextureSize.y;
                float pixels = abs(normal.z);
                if (texels > pixels)
                {
                    float level = 0.5 * log2(texels / max(pixels, 0.01));
                    size = Kind == 0 ? clamp((int)round(level - 0.25), 0, Sizes - 1) : clamp((int)round(level), 0, min(3, Sizes - 1));
                }
            }

            if (Kind == 0)
            {
                // The back of cloth and hair gets light like the front.
                if (dot(t[0].extra + t[1].extra + t[2].extra, normal) * normal.z < 0)
                    turned = -1;
                float turn = ub.x * uc.y - ub.y * uc.x;
                if (abs(turn) > 1e-12)
                {
                    float3 s = (uc.y * ab - ub.y * ac) * sign(turn);
                    float3 d = (ub.x * ac - uc.x * ab) * sign(turn);
                    sideways = length(s) > 1e-9 ? s / length(s) : 0;
                    down = length(d) > 1e-9 ? d / length(d) : 0;
                }
            }

            if (Lines != 0)
            {
                // How many dots it is from each side to the opposite corner. Lines on tiny triangles would only make everything dark.
                float inverse = 1 / normal.z;
                float stepB = ac.y * inverse, stepC = -ab.y * inverse;
                tall.y = 1 / length(float2(stepB, ac.x * inverse));
                tall.z = 1 / length(float2(stepC, ab.x * inverse));
                tall.x = 1 / length(float2(stepB + stepC, (t[2].at.x - t[1].at.x) * inverse));
                lines = min(tall.x, min(tall.y, tall.z)) > 5 * Fine ? 1 : 0;
            }

            float even = 0.30 + 0.70 * abs(normal.z) / length(normal);
            [unroll]
            for (int i = 0; i < 3; i++)
            {
                Dot o;
                // Sculpting shows every triangle in one color of its own.
                float3 own = Kind == 5 && Lines != 0 ? (t[0].extra + t[1].extra + t[2].extra) / 3 : t[i].extra * turned;
                o.where = t[i].where; o.place = t[i].place; o.extra = own; o.tone = t[i].tone; o.light = t[i].light;
                o.depth = t[i].at.z; o.weights = float3(i == 0, i == 1, i == 2);
                o.mark = (t[0].mark + t[1].mark + t[2].mark) / 3; o.sideways = sideways; o.down = down; o.tall = tall; o.even = even; o.size = size; o.lines = lines;
                into.Append(o);
            }
        }

        uint Pack(float3 color)
        {
            color = clamp(color, 0, 255);
            return 0xFF000000u | ((uint)color.z << 16) | ((uint)color.y << 8) | (uint)color.x;
        }

        uint Grey(float shade, float dark)
        {
            uint grey = (uint)((50 + shade * 170) * dark);
            return all(Tint == 0) ? 0xFF000000u | (min(255u, grey + 8u) << 16) | (grey << 8) | grey : Pack(Tint * grey);
        }

        struct Out { uint color : SV_Target0; float depth : SV_Target1; };

        Out Dots(Dot d)
        {
            Out o;
            o.depth = d.depth;
            uint2 where = (uint2)d.where.xy;
            float least = 0.5;
            if (Fine > 1)
            {
                static const float Seen[4] = { 0.2, 0.6, 0.8, 0.4 };
                least = Seen[(where.y & 1) * 2 + (where.x & 1)];
            }

            if (Kind == 0)
            {
                float4 seen = Colors.SampleLevel(Blend, d.place, d.size);
                if (seen.a < least)
                    discard;
                uint4 detail = (uint4)round(Details.SampleLevel(Nearest, d.place, d.size) * 255);
                float2 bump = (float2(detail.xy) - 127.5) / 127.5;
                float shineAmount = detail.z / 255.0, smooth = (detail.w >> 4) / 15.0, metal = (detail.w & 0xF) / 15.0;
                float3 glow = Glows != 0 ? Glow.SampleLevel(Nearest, d.place, d.size).rgb : 0;
                float3 face = d.extra + d.sideways * bump.x + d.down * bump.y;
                face = length(face) > 1e-6 ? normalize(face) : float3(0, 0, 1);
                float3 from = normalize(float3(-0.35, -0.55, 1));
                float3 half = normalize(from + float3(0, 0, 1));
                float lit = 0.58 + 0.6 * max(0, (dot(face, from) + 0.4) / 1.4);
                float sharp = 4 + 120 * smooth * smooth;
                float shine = shineAmount <= 0 ? 0 : pow(max(0, dot(face, half)), sharp) * shineAmount * (0.06 + 0.55 * smooth * smooth);
                float3 result = seen.rgb * (lit * (1 - 0.35 * metal)) + lerp(float3(1, 1, 1), seen.rgb * 1.6, metal) * (shine * (1 + metal));
                result = result * float3(1, 0.96, 1.05) / (1 + 0.16 * result);
                result = result * sqrt(sqrt(max(result, 0))) + glow;
                float3 mixed = Marked != 0 ? d.mark : Tint;
                o.color = Pack((all(mixed == 0) ? result : result * min(mixed, 1) + max(mixed - 1, 0)) * 255);
                return o;
            }

            // Strands of fur stand every way, also sideways to the view. Full light and shadow would turn short fur into dark speckles.
            float light = Kind == 2 && Fur != 0 ? 0.45 + d.light * 0.55 : d.light;
            float shade = Round != 0 ? 0.30 + 0.70 * saturate(light) : d.even;
            float strand = 1;
            if (Kind == 2)
            {
                if (Shown.SampleLevel(Blend, d.place, d.size).r * 255 < 90)
                    discard;
                float raw = Strands.SampleLevel(Edge, frac(d.place), d.size).r * 255;
                strand = clamp(1 + (raw - 128) * (0.65 / 128), 0.45, 1.3);
            }

            float3 tone = d.tone;
            uint color;
            if (Toned != 0)
                color = Pack(tone * (60 + 165 * (shade - 0.30) / 0.70) * Dark * strand);
            else if (Kind == 2)
                color = Grey(min(shade * strand, 1.15), Dark);
            else
                color = Grey(shade, Dark);

            if (Kind == 1)
            {
                float middle = length(d.place - 0.5);
                float dark = middle < 0.08 ? 0.22 : middle < 0.18 ? 0.62 : middle < 0.2 ? 0.4 : 1;
                float3 tint = Toned != 0 ? tone : Tint;
                color = Pack((50 + shade * 170) * dark * (all(tint == 0) ? float3(1, 1, 1) : tint));
            }
            else if (Kind == 5)
                color = Pack(d.extra);

            if (d.lines != 0 && min(d.weights.y * d.tall.y, min(d.weights.z * d.tall.z, d.weights.x * d.tall.x)) < 0.6 * Fine)
                color = 0xFF000000u | (((color >> 1) & 0x7F7F7Fu) + ((color >> 2) & 0x3F3F3Fu));
            o.color = color;
            return o;
        }

        float4 Whole(uint i : SV_VertexID) : SV_Position
        {
            return float4(i == 1 ? 3 : -1, i == 2 ? -3 : 1, 0, 1);
        }

        // One pixel of every four dots. Dots with nothing in them only make it more see-through, not darker.
        Out Smaller(float4 where : SV_Position)
        {
            int3 at = int3((int2)where.xy * 2, 0);
            uint a = Large.Load(at), b = Large.Load(at, int2(1, 0)), c = Large.Load(at, int2(0, 1)), e = Large.Load(at, int2(1, 1));
            Out o;
            o.depth = LargeDepth.Load(at);
            if (a == b && c == e && a == c)
            {
                o.color = a;
                return o;
            }

            uint count = (a >> 24 & 1) + (b >> 24 & 1) + (c >> 24 & 1) + (e >> 24 & 1);
            uint odd = (a & 0xFF00FFu) + (b & 0xFF00FFu) + (c & 0xFF00FFu) + (e & 0xFF00FFu);
            uint green = (a >> 8 & 0xFFu) + (b >> 8 & 0xFFu) + (c >> 8 & 0xFFu) + (e >> 8 & 0xFFu);
            o.color = (count * 255u / 4u) << 24 | ((odd >> 16) / count) << 16 | (green / count) << 8 | (odd & 0xFFFFu) / count;
            return o;
        }
        """;
}
