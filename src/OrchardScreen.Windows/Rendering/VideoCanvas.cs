using OrchardScreen.Client;
using Vortice.DXGI;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OrchardScreen.Windows.Rendering;

/// <summary>The resident YUV planes for decoded strips. The viewer presents them once all rows have been uploaded.</summary>
internal sealed class VideoCanvas : IDisposable
{
    private readonly ID3D11Texture2D[] planes = new ID3D11Texture2D[3];
    private readonly ID3D11ShaderResourceView[] views = new ID3D11ShaderResourceView[3];
    // 软解路径专用的双缓冲暂存纹理，按需懒创建；NVDEC 路径保持零分配、不经过此缓冲。
    private ID3D11Texture2D[][]? staging;
    private int stagingIndex;
    private bool[] stagedDirty = [];
    private CudaPlaneUpload? cuda;
    private int width, height, stripHeight, missing;
    private bool[] covered = [];

    internal int Generation { get; private init; }
    internal MediaSession? Media { get; private init; }
    public int Width => width;
    public int Height => height;
    public bool Complete => width > 0 && missing == 0;
    public ID3D11ShaderResourceView Y => views[0];
    public ID3D11ShaderResourceView U => views[1];
    public ID3D11ShaderResourceView V => views[2];

    /// <summary>The first batch of a generation contains every visible strip. Keep the previous
    /// texture drawable until its replacement is fully uploaded on this D3D context.</summary>
    public static bool Upload(FrameRenderer gpu, DecodedStripBatch batch, ref VideoCanvas? current,
        Action<string>? interopFailure = null, MediaSession? media = null)
    {
        bool replace = current is null || current.Generation != batch.Generation || current.Media != media;
        if (replace && batch.Pictures.Count == 0) return false;
        var target = replace ? new VideoCanvas { Media = media, Generation = batch.Generation } : current!;
        try
        {
            if (replace)
            {
                var first = batch.Pictures[0].Picture;
                target.Resize(gpu, first.Width, batch.CanvasHeight, first.Height);
            }
            if (!target.ApplyBatch(gpu, batch.Pictures, batch.CommitStaged, interopFailure) || !target.Complete) return false;
            if (replace)
            {
                current?.Dispose();
                current = target;
            }
            return true;
        }
        finally
        {
            if (!ReferenceEquals(target, current)) target.Dispose();
        }
    }

    /// <summary>将尚未凑齐整帧的软解条带预拷贝到当前暂存纹理，不修改正在显示的 GPU 平面以避免撕裂。</summary>
    public bool Stage(FrameRenderer gpu, DecodedStripBatch batch)
    {
        if (Generation != batch.Generation || !Complete) return false;
        foreach (var strip in batch.Pictures)
        {
            if (strip.Picture.IsHardware) return false;
            if ((strip.Picture.Width, strip.Picture.Height) != (width, stripHeight)) return false;
        }
        StageSoftwarePictures(gpu, batch.Pictures);
        return true;
    }

    private bool ApplyBatch(FrameRenderer gpu, List<StripPicture> pictures, bool commitStaged, Action<string>? interopFailure)
    {
        DecodedPicture? hardware = null;
        bool hasSoftware = false;
        foreach (var strip in pictures)
        {
            if ((strip.Picture.Width, strip.Picture.Height) != (width, stripHeight)) return false;
            if (strip.Picture.IsHardware) hardware = strip.Picture;
            else hasSoftware = true;
        }

        bool download = false;
        if (hardware is null)
        {
            // An IDR can switch to software without replacing the canvas.
            ReleaseCuda();
        }
        else
        {
            try
            {
                cuda ??= new CudaPlaneUpload(hardware, planes);
                cuda.Copy(pictures, height);
            }
            catch (Exception ex) when (ex is VideoUploadException || CudaPlaneUpload.MissingDriver(ex))
            {
                ReleaseCuda();
                gpu.Device.DeviceRemovedReason.CheckError();
                if (interopFailure is null) throw;
                interopFailure(ex is VideoUploadException ? ex.Message : "The CUDA driver interop API is unavailable.");
                download = true;
            }
        }
        if (hasSoftware) StageSoftwarePictures(gpu, pictures);
        // Switching decoders on an independently decodable strip can produce a mixed batch.
        foreach (var strip in pictures)
        {
            if ((uint)strip.Strip >= covered.Length) continue;
            if (strip.Picture.IsHardware && download)
            {
                try
                {
                    using var host = strip.Picture.Download();
                    StageSinglePicture(gpu, strip.Strip, host);
                }
                catch (InvalidOperationException ex)
                {
                    gpu.Device.DeviceRemovedReason.CheckError();
                    throw new VideoUploadException(ex.Message, ex);
                }
            }
            MarkCovered(strip.Strip);
        }
        if (hasSoftware || download || commitStaged) CommitStaged(gpu);
        return true;
    }

    public void Resize(FrameRenderer gpu, int width, int height, int stripHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stripHeight);
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height,
            mipLevels: 1, bindFlags: BindFlags.ShaderResource);
        Dispose();
        try
        {
            for (int i = 0; i < planes.Length; i++)
            {
                planes[i] = gpu.Device.CreateTexture2D(desc);
                views[i] = gpu.Device.CreateShaderResourceView(planes[i]);
            }
            this.width = width;
            this.height = height;
            this.stripHeight = stripHeight;
            covered = new bool[(height + stripHeight - 1) / stripHeight];
            stagedDirty = new bool[covered.Length];
            missing = covered.Length;
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Copies one strip, clipped to the canvas; a strip entirely below it is ignored. False when the
    /// picture's size differs from the canvas's strips, which leaves the canvas unchanged.</summary>
    public bool Apply(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        if ((picture.Width, picture.Height) != (width, stripHeight)) return false;
        if ((uint)strip >= covered.Length) return true;
        StageSinglePicture(gpu, strip, picture);
        CommitStaged(gpu);
        MarkCovered(strip);
        return true;
    }

    private void EnsureStaging(FrameRenderer gpu)
    {
        if (staging is not null) return;
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)width, (uint)height,
            mipLevels: 1, bindFlags: BindFlags.None);
        desc.Usage = ResourceUsage.Staging;
        desc.CPUAccessFlags = CpuAccessFlags.Write;
        var created = new ID3D11Texture2D[2][];
        try
        {
            for (int b = 0; b < created.Length; b++)
            {
                created[b] = new ID3D11Texture2D[planes.Length];
                for (int i = 0; i < planes.Length; i++)
                    created[b][i] = gpu.Device.CreateTexture2D(desc);
            }
            staging = created;
        }
        catch
        {
            foreach (var set in created)
                if (set is not null)
                    foreach (var tex in set) tex?.Dispose();
            throw;
        }
    }

    private unsafe void StageSoftwarePictures(FrameRenderer gpu, List<StripPicture> pictures)
    {
        EnsureStaging(gpu);
        var buffer = staging![stagingIndex];
        for (int i = 0; i < planes.Length; i++)
        {
            var mapped = gpu.Context.Map(buffer[i], 0, MapMode.Write);
            try
            {
                int dstPitch = checked((int)mapped.RowPitch);
                foreach (var strip in pictures)
                {
                    if (strip.Picture.IsHardware || (uint)strip.Strip >= stagedDirty.Length) continue;
                    CopyPlaneRows(strip.Picture, i, strip.Strip, (byte*)mapped.DataPointer, dstPitch);
                }
            }
            finally { gpu.Context.Unmap(buffer[i], 0); }
        }
        foreach (var strip in pictures)
            if (!strip.Picture.IsHardware && (uint)strip.Strip < stagedDirty.Length)
                stagedDirty[strip.Strip] = true;
    }

    private unsafe void StageSinglePicture(FrameRenderer gpu, int strip, DecodedPicture picture)
    {
        if (picture.IsHardware) throw new InvalidOperationException("CPU upload requires a frame in system memory.");
        EnsureStaging(gpu);
        var buffer = staging![stagingIndex];
        for (int i = 0; i < planes.Length; i++)
        {
            var mapped = gpu.Context.Map(buffer[i], 0, MapMode.Write);
            try { CopyPlaneRows(picture, i, strip, (byte*)mapped.DataPointer, checked((int)mapped.RowPitch)); }
            finally { gpu.Context.Unmap(buffer[i], 0); }
        }
        stagedDirty[strip] = true;
    }

    private unsafe void CopyPlaneRows(DecodedPicture picture, int plane, int strip, byte* baseDst, int dstPitch)
    {
        int top = strip * stripHeight;
        int rows = Math.Min(stripHeight, height - top);
        if (rows <= 0) return;
        byte* src = (byte*)picture.Plane(plane);
        byte* dst = baseDst + (long)top * dstPitch;
        int srcPitch = picture.LineSize(plane);
        if (srcPitch == dstPitch && srcPitch >= width)
        {
            long bytes = (long)(rows - 1) * dstPitch + width;
            Buffer.MemoryCopy(src, dst, bytes, bytes);
            return;
        }
        for (int row = 0; row < rows; row++)
            Buffer.MemoryCopy(src + (long)row * srcPitch, dst + (long)row * dstPitch, width, width);
    }

    private void CommitStaged(FrameRenderer gpu)
    {
        if (staging is null) return;
        var buffer = staging[stagingIndex];
        bool copied = false;
        for (int s = 0; s < stagedDirty.Length;)
        {
            if (!stagedDirty[s]) { s++; continue; }
            int start = s;
            while (s < stagedDirty.Length && stagedDirty[s]) stagedDirty[s++] = false;
            int top = start * stripHeight;
            int bottom = Math.Min(s * stripHeight, height);
            if (top >= bottom) continue;
            var box = new Box(0, top, 0, width, bottom, 1);
            for (int i = 0; i < planes.Length; i++)
                gpu.Context.CopySubresourceRegion(planes[i], 0, 0, (uint)top, 0, buffer[i], 0, box);
            copied = true;
        }
        // 翻转暂存缓冲索引，使下一帧预拷贝与刚提交给 GPU 的拷贝命令零冲突。
        if (copied) stagingIndex ^= 1;
    }

    private void MarkCovered(int strip)
    {
        if (!covered[strip])
        {
            covered[strip] = true;
            missing--;
        }
    }

    private void ReleaseCuda()
    {
        cuda?.Dispose();
        cuda = null;
    }

    public void Dispose()
    {
        ReleaseCuda();
        if (staging is not null)
        {
            foreach (var set in staging)
                if (set is not null)
                    foreach (var tex in set) tex?.Dispose();
            staging = null;
        }
        stagingIndex = 0;
        stagedDirty = [];
        foreach (var view in views) view?.Dispose();
        foreach (var plane in planes) plane?.Dispose();
        Array.Clear(views);
        Array.Clear(planes);
        width = height = stripHeight = missing = 0;
        covered = [];
    }
}
