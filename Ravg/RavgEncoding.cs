using System;
using Godot;

namespace Ravg;

/// <summary>
/// Tuning for <see cref="RavgEncoder"/>. The defaults are the paper's, sized for an icon-sized
/// drawing: a 16x16 lattice with a 15% extended-cell margin and 8 supersamples.
/// </summary>
public sealed class RavgSettings
{
    /// <summary>Cells along the longest side of the art.</summary>
    public int Cells = 16;

    /// <summary>Extended-cell band, as a fraction of a cell. One cell covers a pixel's footprint.</summary>
    public float Overlap = 0.15f;

    /// <summary>Upper bound on supersamples per pixel: 1, 4 or 8.</summary>
    public int MaxSamples = 8;

    /// <summary>Cubic-to-quadratic approximation error, in domain units (the art is 1.0 tall or wide).</summary>
    public float CurveTolerance = 5e-4f;
}

/// <summary>
/// One encoded drawing: the cell streams, the lattice indirection and the gradient ramps, all in the
/// exact byte layouts <c>Shaders/ravg.gdshader</c> reads. Nothing here is a Godot resource, so the
/// encoder and its tests run without an engine.
/// </summary>
public sealed class RavgEncoding
{
    /// <summary>Cell stream texels, <see cref="Image.Format.Rgba8"/>, four bytes per 32-bit word.</summary>
    public byte[] Stream = [];

    /// <summary>Words per stream row. The shader divides a word index by this.</summary>
    public int StreamWidthWords = RavgEncoder.StreamWidthWords;

    /// <summary>Rows in the stream texture.</summary>
    public int StreamRows;

    /// <summary>Words actually used, before padding the last row.</summary>
    public int WordCount;

    /// <summary>Lattice indirection, <see cref="Image.Format.Rgba8"/>: four bytes per cell.</summary>
    public byte[] Indirection = [];

    public int CellsX;
    public int CellsY;

    /// <summary>Gradient ramps, <see cref="Image.Format.Rgba8"/>, 256 wide, one row per gradient.</summary>
    public byte[] Ramp = [];

    public int RampRows;

    /// <summary>Cell size in domain units: <c>1 / Cells</c>.</summary>
    public float CellSize;

    /// <summary>The art's extent in domain units; the longest side is 1.0.</summary>
    public float DomainX;
    public float DomainY;

    /// <summary>Extended-cell margin, as a fraction of a cell.</summary>
    public float Overlap;

    public int CellCount => CellsX * CellsY;

    /// <summary>Stride (extended cell width) in domain units.</summary>
    public float Stride => CellSize * (1f + 2f * Overlap);

    /// <summary>The first stream word of a cell, from the indirection texture.</summary>
    public int CellStart(int cx, int cy)
    {
        int i = (cy * CellsX + cx) * 4;
        return Indirection[i] | (Indirection[i + 1] << 8) | (Indirection[i + 2] << 16);
    }

    /// <summary>Decodes one stream word. The shader does this with <c>uintBitsToFloat</c>.</summary>
    public float Word(int index) => BitConverter.ToSingle(Stream, index * 4);
}
