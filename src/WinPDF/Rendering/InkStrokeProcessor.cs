using System.Globalization;
using System.Numerics;
using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.UI;
using WinPDF.Models;

namespace WinPDF.Rendering;

/// <summary>
/// A filled circle primitive in target ink coordinates.
/// </summary>
/// <param name="Cx">Center X coordinate.</param>
/// <param name="Cy">Center Y coordinate.</param>
/// <param name="Radius">Circle radius.</param>
public readonly record struct InkCirclePrimitive(float Cx, float Cy, float Radius);

/// <summary>
/// A positively oriented quadrilateral primitive connecting two adjacent ink discs.
/// </summary>
/// <param name="V0">First vertex.</param>
/// <param name="V1">Second vertex.</param>
/// <param name="V2">Third vertex.</param>
/// <param name="V3">Fourth vertex.</param>
public readonly record struct InkQuadPrimitive(Vector2 V0, Vector2 V1, Vector2 V2, Vector2 V3);

/// <summary>
/// A positively oriented triangle wedge closing an outer bend gap between adjacent quads.
/// </summary>
/// <param name="V0">First vertex.</param>
/// <param name="V1">Second vertex.</param>
/// <param name="V2">Third vertex.</param>
public readonly record struct InkTrianglePrimitive(Vector2 V0, Vector2 V1, Vector2 V2);

/// <summary>
/// Hole-free, positive-winding primitive decomposition of a variable-width pressure-sensitive stroke.
/// </summary>
/// <param name="Circles">Endpoint and joint discs.</param>
/// <param name="Quads">External-tangent capsule quads.</param>
/// <param name="Wedges">Outer bend closure wedges.</param>
public sealed record InkVariableWidthGeometry(
    IReadOnlyList<InkCirclePrimitive> Circles,
    IReadOnlyList<InkQuadPrimitive> Quads,
    IReadOnlyList<InkTrianglePrimitive> Wedges);

/// <summary>
/// A cubic Bezier segment representing a portion of a uniform-width ink centerline.
/// </summary>
/// <param name="P0">Start point.</param>
/// <param name="C1">First control point.</param>
/// <param name="C2">Second control point.</param>
/// <param name="P3">End point.</param>
public readonly record struct InkCubicSegment(Vector2 P0, Vector2 C1, Vector2 C2, Vector2 P3);

/// <summary>
/// Pure geometry, smoothing, simplification, variable-width ribbon generation,
/// Win2D wet-ink rendering, PDF <c>/AP</c> serialization, and eraser hit-testing
/// for freehand pen/ink strokes.
/// </summary>
public static class InkStrokeProcessor
{
    private const int EndCapSegments = 6;

    /// <summary>
    /// Shared round-cap/round-join Win2D stroke style for uniform-width wet ink rendering.
    /// </summary>
    public static CanvasStrokeStyle UniformStrokeStyle { get; } = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round,
    };

    /// <summary>
    /// Computes the half-width (radius) for a sample given the base stroke width and stylus pressure.
    /// </summary>
    /// <param name="baseWidth">Nominal stroke width in target units (DIPs or PDF points).</param>
    /// <param name="pressure">Normalized stylus pressure in <c>[0, 1]</c>.</param>
    /// <param name="hasPressureVariation">Whether pressure sensitivity modulates stroke width.</param>
    /// <returns>Half-width in target units.</returns>
    public static float ComputeHalfWidth(float baseWidth, float pressure, bool hasPressureVariation)
    {
        float clampedBase = Math.Clamp(baseWidth, 0.5f, 48f);
        if (!hasPressureVariation)
        {
            return clampedBase * 0.5f;
        }

        float p = Math.Clamp(pressure, 0.04f, 1.0f);
        // Natural calligraphy response: light touch -> ~0.32x, nominal 0.5 -> ~1.05x, firm press -> ~1.78x.
        float scale = 0.22f + (1.56f * MathF.Pow(p, 0.90f));
        return Math.Max(0.35f, clampedBase * scale * 0.5f);
    }

    /// <summary>
    /// Applies corner-preserving weighted smoothing to reduce hardware pointer jitter
    /// while keeping sharp corners and exact start/end coordinates intact.
    /// </summary>
    /// <param name="samples">Raw input stroke samples.</param>
    /// <returns>Smoothed stroke samples.</returns>
    public static List<PdfInkSample> SmoothSamples(IReadOnlyList<PdfInkSample> samples)
        => SmoothSamplesCornerPreserving(samples);

    /// <summary>
    /// Deterministic sample preparation pipeline shared identically by Win2D wet-ink and PDF dry-ink:
    /// deduplicates near-coincident samples, trims pen-lift micro-backtracks, applies corner-preserving
    /// smoothing, and simplifies with high-fidelity pressure-aware Ramer-Douglas-Peucker.
    /// </summary>
    /// <param name="rawSamples">Raw stroke samples in target units.</param>
    /// <param name="hasPressureVariation">Whether stylus pressure modulates stroke width.</param>
    /// <param name="unitScale">Scale factor relative to PDF points (<c>1.0</c> for PDF points, <c>DipsPerPoint</c> for page DIPs).</param>
    /// <returns>Prepared samples ready for curve subdivision and rendering.</returns>
    public static List<PdfInkSample> PrepareStrokeSamples(
        IReadOnlyList<PdfInkSample> rawSamples,
        bool hasPressureVariation,
        float unitScale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(rawSamples);
        if (rawSamples.Count == 0)
        {
            return [];
        }

        float s = MathF.Max(0.1f, unitScale);
        List<PdfInkSample> deduped = DeduplicateNearPointsPreserveEndpoints(rawSamples, minDist: 0.08f * s);
        List<PdfInkSample> trimmed = TrimEndMicroHooks(deduped, s);
        List<PdfInkSample> smoothed = trimmed.Count >= 3
            ? SmoothSamplesCornerPreserving(trimmed)
            : trimmed;
        return smoothed.Count > 2
            ? SimplifySamples(smoothed, epsilon: 0.06f * s, preservePressure: hasPressureVariation)
            : smoothed;
    }

    private static List<PdfInkSample> SmoothSamplesCornerPreserving(IReadOnlyList<PdfInkSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        int count = samples.Count;
        List<PdfInkSample> result = new(count);
        if (count == 0)
        {
            return result;
        }

        if (count <= 2)
        {
            for (int i = 0; i < count; i++)
            {
                result.Add(samples[i]);
            }

            return result;
        }

        result.Add(samples[0]);
        for (int i = 1; i < count - 1; i++)
        {
            PdfInkSample prev = samples[i - 1];
            PdfInkSample curr = samples[i];
            PdfInkSample next = samples[i + 1];

            Vector2 vIn = new(curr.X - prev.X, curr.Y - prev.Y);
            Vector2 vOut = new(next.X - curr.X, next.Y - curr.Y);
            float lenInSq = vIn.LengthSquared();
            float lenOutSq = vOut.LengthSquared();

            bool isSharpCorner = false;
            if (lenInSq > 1e-6f && lenOutSq > 1e-6f)
            {
                float dot = Vector2.Dot(vIn / MathF.Sqrt(lenInSq), vOut / MathF.Sqrt(lenOutSq));
                isSharpCorner = dot < 0.25f;
            }

            float x;
            float y;
            float p;
            if (isSharpCorner)
            {
                x = (prev.X * 0.05f) + (curr.X * 0.90f) + (next.X * 0.05f);
                y = (prev.Y * 0.05f) + (curr.Y * 0.90f) + (next.Y * 0.05f);
                p = (prev.Pressure * 0.20f) + (curr.Pressure * 0.60f) + (next.Pressure * 0.20f);
            }
            else
            {
                x = (prev.X * 0.25f) + (curr.X * 0.50f) + (next.X * 0.25f);
                y = (prev.Y * 0.25f) + (curr.Y * 0.50f) + (next.Y * 0.25f);
                p = (prev.Pressure * 0.25f) + (curr.Pressure * 0.50f) + (next.Pressure * 0.25f);
            }

            result.Add(new PdfInkSample(x, y, p));
        }

        result.Add(samples[count - 1]);
        return result;
    }

    private static List<PdfInkSample> TrimEndMicroHooks(IReadOnlyList<PdfInkSample> samples, float unitScale)
    {
        if (samples.Count < 4)
        {
            return new List<PdfInkSample>(samples);
        }

        double totalArc = 0.0;
        for (int i = 1; i < samples.Count; i++)
        {
            totalArc += double.Hypot(samples[i].X - samples[i - 1].X, samples[i].Y - samples[i - 1].Y);
        }

        if (totalArc <= 2.5 * unitScale)
        {
            return new List<PdfInkSample>(samples);
        }

        List<PdfInkSample> result = new(samples);
        float maxHookLen = 1.2f * unitScale;
        for (int pass = 0; pass < 2 && result.Count >= 4; pass++)
        {
            PdfInkSample last = result[^1];
            PdfInkSample pivot = result[^2];
            Vector2 lastVec = new(last.X - pivot.X, last.Y - pivot.Y);
            float lastLen = lastVec.Length();
            if (lastLen >= maxHookLen)
            {
                break;
            }

            Vector2 prevDir = Vector2.Zero;
            for (int i = result.Count - 2; i >= 1; i--)
            {
                Vector2 seg = new(result[i].X - result[i - 1].X, result[i].Y - result[i - 1].Y);
                float lenSq = seg.LengthSquared();
                if (lenSq >= maxHookLen * maxHookLen)
                {
                    prevDir = seg / MathF.Sqrt(lenSq);
                    break;
                }
            }

            if (prevDir.LengthSquared() <= 1e-4f)
            {
                break;
            }

            bool isBacktrack = lastLen <= 1e-4f || Vector2.Dot(prevDir, lastVec / lastLen) < -0.35f;
            if (!isBacktrack)
            {
                break;
            }

            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    /// <summary>
    /// Simplifies a stroke using Ramer-Douglas-Peucker while optionally preserving significant pressure changes.
    /// </summary>
    /// <param name="samples">Input samples (typically smoothed).</param>
    /// <param name="epsilon">Maximum perpendicular geometric deviation in target units.</param>
    /// <param name="preservePressure">Whether to retain vertices where stylus pressure shifts noticeably.</param>
    /// <returns>Simplified sample list.</returns>
    public static List<PdfInkSample> SimplifySamples(
        IReadOnlyList<PdfInkSample> samples,
        float epsilon,
        bool preservePressure)
    {
        ArgumentNullException.ThrowIfNull(samples);
        int n = samples.Count;
        if (n <= 2)
        {
            return new List<PdfInkSample>(samples);
        }

        bool[] keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;

        float epsSq = MathF.Max(0.0001f, epsilon * epsilon);
        Stack<(int Start, int End)> stack = new(32);
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            (int start, int end) = stack.Pop();
            if (end - start <= 1)
            {
                continue;
            }

            PdfInkSample a = samples[start];
            PdfInkSample b = samples[end];
            float maxDistSq = -1f;
            int splitIdx = -1;

            for (int i = start + 1; i < end; i++)
            {
                PdfInkSample c = samples[i];
                float distSq = PointToSegmentDistanceSquared(c.X, c.Y, a.X, a.Y, b.X, b.Y);
                if (preservePressure)
                {
                    float t = (float)(i - start) / (end - start);
                    float interpP = a.Pressure + ((b.Pressure - a.Pressure) * t);
                    float pDiff = MathF.Abs(c.Pressure - interpP);
                    if (pDiff > 0.025f)
                    {
                        float pressurePenalty = (pDiff * 18f) * epsilon;
                        distSq = MathF.Max(distSq, pressurePenalty * pressurePenalty);
                    }
                }

                if (distSq > maxDistSq)
                {
                    maxDistSq = distSq;
                    splitIdx = i;
                }
            }

            if (splitIdx > start && maxDistSq > epsSq)
            {
                keep[splitIdx] = true;
                stack.Push((start, splitIdx));
                stack.Push((splitIdx, end));
            }
        }

        List<PdfInkSample> output = new(n);
        for (int i = 0; i < n; i++)
        {
            if (keep[i])
            {
                output.Add(samples[i]);
            }
        }

        return output;
    }

    /// <summary>
    /// Builds a closed variable-width outline polygon (ribbon with rounded caps) for a pressure-sensitive stroke.
    /// </summary>
    /// <param name="samples">Stroke samples.</param>
    /// <param name="baseWidth">Nominal stroke width in target units.</param>
    /// <returns>Ordered polygon vertices forming a closed contour.</returns>
    public static List<Vector2> BuildVariableWidthContour(IReadOnlyList<PdfInkSample> samples, float baseWidth)
    {
        ArgumentNullException.ThrowIfNull(samples);
        List<PdfInkSample> clean = DeduplicateNearPoints(samples, minDist: 0.15f);
        if (clean.Count == 0)
        {
            return [];
        }

        if (clean.Count == 1)
        {
            float r = ComputeHalfWidth(baseWidth, clean[0].Pressure, hasPressureVariation: true);
            return BuildCirclePolygon(clean[0].X, clean[0].Y, r, segments: 12);
        }

        int n = clean.Count;
        Vector2[] leftPts = new Vector2[n];
        Vector2[] rightPts = new Vector2[n];
        Vector2[] tangents = new Vector2[n];

        for (int i = 0; i < n; i++)
        {
            Vector2 t;
            if (i == 0)
            {
                t = NormalizeSafe(new Vector2(clean[1].X - clean[0].X, clean[1].Y - clean[0].Y));
            }
            else if (i == n - 1)
            {
                t = NormalizeSafe(new Vector2(clean[n - 1].X - clean[n - 2].X, clean[n - 1].Y - clean[n - 2].Y));
            }
            else
            {
                Vector2 tIn = NormalizeSafe(new Vector2(clean[i].X - clean[i - 1].X, clean[i].Y - clean[i - 1].Y));
                Vector2 tOut = NormalizeSafe(new Vector2(clean[i + 1].X - clean[i].X, clean[i + 1].Y - clean[i].Y));
                Vector2 avg = tIn + tOut;
                t = avg.LengthSquared() > 1e-4f ? Vector2.Normalize(avg) : tOut;
            }

            tangents[i] = t;
            Vector2 leftNormal = new(-t.Y, t.X);
            float r = ComputeHalfWidth(baseWidth, clean[i].Pressure, hasPressureVariation: true);
            Vector2 center = new(clean[i].X, clean[i].Y);
            leftPts[i] = center + (leftNormal * r);
            rightPts[i] = center - (leftNormal * r);
        }

        List<Vector2> contour = new((n * 2) + (EndCapSegments * 2) + 4);

        // Start cap: sweep semicircle from rightPts[0] around behind start to leftPts[0].
        Vector2 startCenter = new(clean[0].X, clean[0].Y);
        float startR = ComputeHalfWidth(baseWidth, clean[0].Pressure, hasPressureVariation: true);
        float startBaseAngle = MathF.Atan2(-tangents[0].X, tangents[0].Y);
        for (int s = 1; s < EndCapSegments; s++)
        {
            float frac = (float)s / EndCapSegments;
            float angle = startBaseAngle - (MathF.PI * frac);
            contour.Add(new Vector2(
                startCenter.X + (MathF.Cos(angle) * startR),
                startCenter.Y + (MathF.Sin(angle) * startR)));
        }

        // Left side forward.
        for (int i = 0; i < n; i++)
        {
            contour.Add(leftPts[i]);
        }

        // End cap: sweep semicircle from leftPts[n-1] around ahead of end to rightPts[n-1].
        Vector2 endCenter = new(clean[n - 1].X, clean[n - 1].Y);
        float endR = ComputeHalfWidth(baseWidth, clean[n - 1].Pressure, hasPressureVariation: true);
        float endLeftAngle = MathF.Atan2(tangents[n - 1].X, -tangents[n - 1].Y);
        for (int s = 1; s < EndCapSegments; s++)
        {
            float frac = (float)s / EndCapSegments;
            float angle = endLeftAngle - (MathF.PI * frac);
            contour.Add(new Vector2(
                endCenter.X + (MathF.Cos(angle) * endR),
                endCenter.Y + (MathF.Sin(angle) * endR)));
        }

        // Right side backward.
        for (int i = n - 1; i >= 0; i--)
        {
            contour.Add(rightPts[i]);
        }

        return contour;
    }

    private static void ComputeClampedArmEndpoints(
        PdfInkSample prev,
        PdfInkSample curr,
        PdfInkSample next,
        float maxArm,
        out PdfInkSample armIn,
        out PdfInkSample armOut)
    {
        float dxIn = prev.X - curr.X;
        float dyIn = prev.Y - curr.Y;
        float distIn = MathF.Sqrt((dxIn * dxIn) + (dyIn * dyIn));
        if (distIn > 1e-4f)
        {
            float tIn = MathF.Min(0.5f, maxArm / distIn);
            armIn = new PdfInkSample(
                curr.X + (dxIn * tIn),
                curr.Y + (dyIn * tIn),
                curr.Pressure + ((prev.Pressure - curr.Pressure) * tIn));
        }
        else
        {
            armIn = curr;
        }

        float dxOut = next.X - curr.X;
        float dyOut = next.Y - curr.Y;
        float distOut = MathF.Sqrt((dxOut * dxOut) + (dyOut * dyOut));
        if (distOut > 1e-4f)
        {
            float tOut = MathF.Min(0.5f, maxArm / distOut);
            armOut = new PdfInkSample(
                curr.X + (dxOut * tOut),
                curr.Y + (dyOut * tOut),
                curr.Pressure + ((next.Pressure - curr.Pressure) * tOut));
        }
        else
        {
            armOut = curr;
        }
    }

    /// <summary>
    /// Subdivides a prepared centerline into a <c>C^1</c>-smooth sequence of samples using
    /// clamped-arm quadratic midpoint rounding so curves stay buttery smooth and zig-zag legs stay crisp.
    /// </summary>
    /// <param name="prepared">Prepared stroke samples.</param>
    /// <param name="unitScale">Scale factor relative to PDF points.</param>
    /// <returns>Subdivided centerline samples.</returns>
    public static List<PdfInkSample> SubdivideSmoothCenterline(IReadOnlyList<PdfInkSample> prepared, float unitScale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        int n = prepared.Count;
        if (n <= 2)
        {
            return new List<PdfInkSample>(prepared);
        }

        float s = MathF.Max(0.1f, unitScale);
        float maxArm = 2.5f * s;
        float minStepSq = (0.02f * s) * (0.02f * s);
        List<PdfInkSample> output = new(n * 3);
        output.Add(prepared[0]);

        for (int i = 1; i < n - 1; i++)
        {
            ComputeClampedArmEndpoints(prepared[i - 1], prepared[i], prepared[i + 1], maxArm, out PdfInkSample armIn, out PdfInkSample armOut);
            PdfInkSample prevOut = output[^1];
            float dxPrev = armIn.X - prevOut.X;
            float dyPrev = armIn.Y - prevOut.Y;
            if ((dxPrev * dxPrev) + (dyPrev * dyPrev) > minStepSq)
            {
                output.Add(armIn);
            }

            float devSq = PointToSegmentDistanceSquared(prepared[i].X, prepared[i].Y, armIn.X, armIn.Y, armOut.X, armOut.Y);
            float dev = MathF.Sqrt(MathF.Max(0f, devSq));
            int steps = Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(dev / (0.05f * s))), 1, 8);
            for (int k = 1; k <= steps; k++)
            {
                float t = (float)k / steps;
                float u = 1f - t;
                float qx = (u * u * armIn.X) + (2f * u * t * prepared[i].X) + (t * t * armOut.X);
                float qy = (u * u * armIn.Y) + (2f * u * t * prepared[i].Y) + (t * t * armOut.Y);
                float qp = (u * u * armIn.Pressure) + (2f * u * t * prepared[i].Pressure) + (t * t * armOut.Pressure);
                output.Add(new PdfInkSample(qx, qy, qp));
            }
        }

        PdfInkSample last = prepared[n - 1];
        PdfInkSample tail = output[^1];
        if (((last.X - tail.X) * (last.X - tail.X)) + ((last.Y - tail.Y) * (last.Y - tail.Y)) > minStepSq)
        {
            output.Add(last);
        }
        else
        {
            output[^1] = last;
        }

        return output;
    }

    /// <summary>
    /// Converts a prepared centerline into exact cubic Bezier segments using the same clamped-arm
    /// quadratic midpoint spline as <see cref="SubdivideSmoothCenterline"/>.
    /// </summary>
    /// <param name="prepared">Prepared stroke samples.</param>
    /// <param name="unitScale">Scale factor relative to PDF points.</param>
    /// <returns>Ordered cubic Bezier segments.</returns>
    public static List<InkCubicSegment> BuildUniformCubicCurve(IReadOnlyList<PdfInkSample> prepared, float unitScale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        int n = prepared.Count;
        List<InkCubicSegment> segments = new(Math.Max(1, n * 2));
        if (n < 2)
        {
            return segments;
        }

        if (n == 2)
        {
            Vector2 p0 = new(prepared[0].X, prepared[0].Y);
            Vector2 p3 = new(prepared[1].X, prepared[1].Y);
            segments.Add(new InkCubicSegment(
                p0,
                Vector2.Lerp(p0, p3, 1f / 3f),
                Vector2.Lerp(p0, p3, 2f / 3f),
                p3));
            return segments;
        }

        float s = MathF.Max(0.1f, unitScale);
        float maxArm = 2.5f * s;
        float minStepSq = (0.02f * s) * (0.02f * s);
        Vector2 cursor = new(prepared[0].X, prepared[0].Y);

        for (int i = 1; i < n - 1; i++)
        {
            ComputeClampedArmEndpoints(prepared[i - 1], prepared[i], prepared[i + 1], maxArm, out PdfInkSample armInS, out PdfInkSample armOutS);
            Vector2 armIn = new(armInS.X, armInS.Y);
            Vector2 ctrl = new(prepared[i].X, prepared[i].Y);
            Vector2 armOut = new(armOutS.X, armOutS.Y);

            if (Vector2.DistanceSquared(cursor, armIn) > minStepSq)
            {
                segments.Add(new InkCubicSegment(
                    cursor,
                    Vector2.Lerp(cursor, armIn, 1f / 3f),
                    Vector2.Lerp(cursor, armIn, 2f / 3f),
                    armIn));
                cursor = armIn;
            }

            if (Vector2.DistanceSquared(cursor, armOut) > minStepSq)
            {
                Vector2 c1 = cursor + ((2f / 3f) * (ctrl - cursor));
                Vector2 c2 = armOut + ((2f / 3f) * (ctrl - armOut));
                segments.Add(new InkCubicSegment(cursor, c1, c2, armOut));
                cursor = armOut;
            }
        }

        Vector2 endPt = new(prepared[n - 1].X, prepared[n - 1].Y);
        if (Vector2.DistanceSquared(cursor, endPt) > minStepSq || segments.Count == 0)
        {
            segments.Add(new InkCubicSegment(
                cursor,
                Vector2.Lerp(cursor, endPt, 1f / 3f),
                Vector2.Lerp(cursor, endPt, 2f / 3f),
                endPt));
        }

        return segments;
    }

    /// <summary>
    /// Builds hole-free, positive-winding tapered-capsule and joint-disc primitives for a pressure-sensitive stroke.
    /// Guarantees zero winding-cancellation holes on self-overlaps and zero corner/endpoint spikes.
    /// </summary>
    /// <param name="prepared">Prepared stroke samples.</param>
    /// <param name="baseWidth">Nominal stroke width in target units.</param>
    /// <param name="unitScale">Scale factor relative to PDF points.</param>
    /// <returns>Decomposed circle, quad, and wedge primitives.</returns>
    public static InkVariableWidthGeometry BuildVariableWidthGeometry(
        IReadOnlyList<PdfInkSample> prepared,
        float baseWidth,
        float unitScale = 1.0f)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        List<PdfInkSample> pts = SubdivideSmoothCenterline(prepared, unitScale);
        if (pts.Count == 0)
        {
            return new InkVariableWidthGeometry([], [], []);
        }

        if (pts.Count == 1)
        {
            float r0 = ComputeHalfWidth(baseWidth, pts[0].Pressure, hasPressureVariation: true);
            return new InkVariableWidthGeometry([new InkCirclePrimitive(pts[0].X, pts[0].Y, r0)], [], []);
        }

        List<InkCirclePrimitive> circles = new(pts.Count);
        List<InkQuadPrimitive> quads = new(pts.Count);
        List<InkTrianglePrimitive> wedges = new(pts.Count);

        float prevR = ComputeHalfWidth(baseWidth, pts[0].Pressure, hasPressureVariation: true);
        Vector2 prevCenter = new(pts[0].X, pts[0].Y);
        circles.Add(new InkCirclePrimitive(prevCenter.X, prevCenter.Y, prevR));

        bool hasPrevQuad = false;
        Vector2 prevBL = default;
        Vector2 prevBR = default;
        Vector2 prevDir = default;

        for (int i = 1; i < pts.Count; i++)
        {
            Vector2 b = new(pts[i].X, pts[i].Y);
            float rB = ComputeHalfWidth(baseWidth, pts[i].Pressure, hasPressureVariation: true);
            Vector2 diff = b - prevCenter;
            float d = diff.Length();

            if (d <= MathF.Abs(prevR - rB) + 1e-4f)
            {
                if (rB > prevR)
                {
                    circles.Add(new InkCirclePrimitive(b.X, b.Y, rB));
                    prevCenter = b;
                    prevR = rB;
                }

                continue;
            }

            Vector2 u = diff / d;
            Vector2 n = new(-u.Y, u.X);
            float sinA = Math.Clamp((prevR - rB) / d, -0.9999f, 0.9999f);
            float cosA = MathF.Sqrt(MathF.Max(0f, 1f - (sinA * sinA)));

            Vector2 tL = (u * sinA) + (n * cosA);
            Vector2 tR = (u * sinA) - (n * cosA);

            Vector2 aL = prevCenter + (tL * prevR);
            Vector2 aR = prevCenter + (tR * prevR);
            Vector2 bR = b + (tR * rB);
            Vector2 bL = b + (tL * rB);

            // Ensure strictly positive signed area (Cross(aR - aL, bR - aR) > 0).
            if (Cross(aL, aR, bR) < 0f)
            {
                quads.Add(new InkQuadPrimitive(aL, bL, bR, aR));
            }
            else
            {
                quads.Add(new InkQuadPrimitive(aL, aR, bR, bL));
            }

            if (hasPrevQuad)
            {
                float dot = Vector2.Dot(prevDir, u);
                if (dot < 0.965f)
                {
                    circles.Add(new InkCirclePrimitive(prevCenter.X, prevCenter.Y, prevR));
                }
                else
                {
                    float crossTurn = (prevDir.X * u.Y) - (prevDir.Y * u.X);
                    if (crossTurn > 1e-5f)
                    {
                        AddPositiveWedge(wedges, prevCenter, prevBR, aR);
                    }
                    else if (crossTurn < -1e-5f)
                    {
                        AddPositiveWedge(wedges, prevCenter, prevBL, aL);
                    }
                }
            }

            prevCenter = b;
            prevR = rB;
            hasPrevQuad = true;
            prevBL = bL;
            prevBR = bR;
            prevDir = u;
        }

        circles.Add(new InkCirclePrimitive(prevCenter.X, prevCenter.Y, prevR));
        PdfInkSample last = pts[^1];
        float lastR = ComputeHalfWidth(baseWidth, last.Pressure, hasPressureVariation: true);
        if (Vector2.DistanceSquared(prevCenter, new Vector2(last.X, last.Y)) > 1e-4f)
        {
            circles.Add(new InkCirclePrimitive(last.X, last.Y, lastR));
        }

        return new InkVariableWidthGeometry(circles, quads, wedges);
    }

    private static void AddPositiveWedge(List<InkTrianglePrimitive> wedges, Vector2 v0, Vector2 v1, Vector2 v2)
    {
        float area2 = Cross(v0, v1, v2);
        if (MathF.Abs(area2) <= 1e-5f)
        {
            return;
        }

        if (area2 > 0f)
        {
            wedges.Add(new InkTrianglePrimitive(v0, v1, v2));
        }
        else
        {
            wedges.Add(new InkTrianglePrimitive(v0, v2, v1));
        }
    }

    /// <summary>
    /// Draws a live wet-ink stroke onto a Win2D <see cref="CanvasDrawingSession"/> with optional pressure-driven width,
    /// using the exact same <see cref="PrepareStrokeSamples"/> and geometry builders as PDF persistence.
    /// </summary>
    /// <param name="ds">Target Win2D drawing session.</param>
    /// <param name="dipSamples">Stroke samples in page DIPs (origin at page top-left).</param>
    /// <param name="hasPressureVariation">Whether pressure controls stroke thickness.</param>
    /// <param name="baseWidthDip">Nominal brush width in page DIPs.</param>
    /// <param name="color">Stroke RGBA color.</param>
    /// <param name="offsetX">Horizontal canvas offset in DIPs (for high-res detail patch alignment).</param>
    /// <param name="offsetY">Vertical canvas offset in DIPs (for high-res detail patch alignment).</param>
    public static void DrawWetInkStroke(
        CanvasDrawingSession ds,
        IReadOnlyList<PdfInkSample> dipSamples,
        bool hasPressureVariation,
        float baseWidthDip,
        Color color,
        float offsetX,
        float offsetY)
    {
        if (dipSamples.Count == 0)
        {
            return;
        }

        const float DipScale = (float)PageCoordinateTransform.DipsPerPoint;
        List<PdfInkSample> prepared = PrepareStrokeSamples(dipSamples, hasPressureVariation, unitScale: DipScale);
        if (prepared.Count == 0)
        {
            return;
        }

        if (prepared.Count == 1)
        {
            float r = ComputeHalfWidth(baseWidthDip, prepared[0].Pressure, hasPressureVariation);
            ds.FillCircle(prepared[0].X + offsetX, prepared[0].Y + offsetY, r, color);
            return;
        }

        if (hasPressureVariation)
        {
            InkVariableWidthGeometry geoData = BuildVariableWidthGeometry(prepared, baseWidthDip, unitScale: DipScale);
            if (geoData.Circles.Count == 0 && geoData.Quads.Count == 0)
            {
                return;
            }

            using CanvasPathBuilder pb = new(ds);
            pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

            for (int i = 0; i < geoData.Circles.Count; i++)
            {
                InkCirclePrimitive c = geoData.Circles[i];
                float cx = c.Cx + offsetX;
                float cy = c.Cy + offsetY;
                float r = c.Radius;
                float k = 0.55228475f * r;
                pb.BeginFigure(cx + r, cy);
                pb.AddCubicBezier(new Vector2(cx + r, cy + k), new Vector2(cx + k, cy + r), new Vector2(cx, cy + r));
                pb.AddCubicBezier(new Vector2(cx - k, cy + r), new Vector2(cx - r, cy + k), new Vector2(cx - r, cy));
                pb.AddCubicBezier(new Vector2(cx - r, cy - k), new Vector2(cx - k, cy - r), new Vector2(cx, cy - r));
                pb.AddCubicBezier(new Vector2(cx + k, cy - r), new Vector2(cx + r, cy - k), new Vector2(cx + r, cy));
                pb.EndFigure(CanvasFigureLoop.Closed);
            }

            for (int i = 0; i < geoData.Quads.Count; i++)
            {
                InkQuadPrimitive q = geoData.Quads[i];
                pb.BeginFigure(q.V0.X + offsetX, q.V0.Y + offsetY);
                pb.AddLine(q.V1.X + offsetX, q.V1.Y + offsetY);
                pb.AddLine(q.V2.X + offsetX, q.V2.Y + offsetY);
                pb.AddLine(q.V3.X + offsetX, q.V3.Y + offsetY);
                pb.EndFigure(CanvasFigureLoop.Closed);
            }

            for (int i = 0; i < geoData.Wedges.Count; i++)
            {
                InkTrianglePrimitive w = geoData.Wedges[i];
                pb.BeginFigure(w.V0.X + offsetX, w.V0.Y + offsetY);
                pb.AddLine(w.V1.X + offsetX, w.V1.Y + offsetY);
                pb.AddLine(w.V2.X + offsetX, w.V2.Y + offsetY);
                pb.EndFigure(CanvasFigureLoop.Closed);
            }

            using CanvasGeometry geo = CanvasGeometry.CreatePath(pb);
            ds.FillGeometry(geo, color);
        }
        else
        {
            List<InkCubicSegment> segments = BuildUniformCubicCurve(prepared, unitScale: DipScale);
            if (segments.Count == 0)
            {
                return;
            }

            using CanvasPathBuilder pb = new(ds);
            pb.BeginFigure(segments[0].P0.X + offsetX, segments[0].P0.Y + offsetY);
            for (int i = 0; i < segments.Count; i++)
            {
                InkCubicSegment seg = segments[i];
                pb.AddCubicBezier(
                    new Vector2(seg.C1.X + offsetX, seg.C1.Y + offsetY),
                    new Vector2(seg.C2.X + offsetX, seg.C2.Y + offsetY),
                    new Vector2(seg.P3.X + offsetX, seg.P3.Y + offsetY));
            }

            pb.EndFigure(CanvasFigureLoop.Open);
            using CanvasGeometry geo = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(geo, color, Math.Max(0.75f, baseWidthDip), UniformStrokeStyle);
        }
    }

    /// <summary>
    /// Builds a PDF normal appearance stream (<c>/AP /N</c>) for one or more freehand ink strokes in PDF user space.
    /// Emits hole-free positive-winding variable-width primitives for pressure-sensitive strokes
    /// and smooth round-cap cubic Bezier curves for uniform strokes.
    /// </summary>
    /// <param name="strokes">Prepared strokes in PDF user space (points).</param>
    /// <param name="color">Stroke color.</param>
    /// <param name="baseWidthPt">Nominal stroke width in PDF points.</param>
    /// <returns>PDF content stream commands.</returns>
    public static string BuildPdfAppearanceStream(
        IReadOnlyList<PdfInkStrokeData> strokes,
        PdfAnnotationColor color,
        float baseWidthPt)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        double r = color.R / 255.0;
        double g = color.G / 255.0;
        double b = color.B / 255.0;
        float clampedWidth = Math.Clamp(baseWidthPt, 0.5f, 32f);

        StringBuilder sb = new(1024);
        sb.Append(CultureInfo.InvariantCulture, $"q 1 J 1 j {clampedWidth:F2} w {r:F3} {g:F3} {b:F3} RG {r:F3} {g:F3} {b:F3} rg ");

        for (int s = 0; s < strokes.Count; s++)
        {
            PdfInkStrokeData stroke = strokes[s];
            if (stroke.Samples.Count == 0)
            {
                continue;
            }

            if (stroke.HasPressureVariation)
            {
                InkVariableWidthGeometry geo = BuildVariableWidthGeometry(stroke.Samples, clampedWidth, unitScale: 1.0f);
                if (geo.Circles.Count == 0 && geo.Quads.Count == 0)
                {
                    continue;
                }

                for (int i = 0; i < geo.Circles.Count; i++)
                {
                    InkCirclePrimitive c = geo.Circles[i];
                    float k = 0.55228475f * c.Radius;
                    sb.Append(CultureInfo.InvariantCulture, $"{(c.Cx + c.Radius):F2} {c.Cy:F2} m ");
                    sb.Append(CultureInfo.InvariantCulture, $"{(c.Cx + c.Radius):F2} {(c.Cy + k):F2} {(c.Cx + k):F2} {(c.Cy + c.Radius):F2} {c.Cx:F2} {(c.Cy + c.Radius):F2} c ");
                    sb.Append(CultureInfo.InvariantCulture, $"{(c.Cx - k):F2} {(c.Cy + c.Radius):F2} {(c.Cx - c.Radius):F2} {(c.Cy + k):F2} {(c.Cx - c.Radius):F2} {c.Cy:F2} c ");
                    sb.Append(CultureInfo.InvariantCulture, $"{(c.Cx - c.Radius):F2} {(c.Cy - k):F2} {(c.Cx - k):F2} {(c.Cy - c.Radius):F2} {c.Cx:F2} {(c.Cy - c.Radius):F2} c ");
                    sb.Append(CultureInfo.InvariantCulture, $"{(c.Cx + k):F2} {(c.Cy - c.Radius):F2} {(c.Cx + c.Radius):F2} {(c.Cy - k):F2} {(c.Cx + c.Radius):F2} {c.Cy:F2} c h ");
                }

                for (int i = 0; i < geo.Quads.Count; i++)
                {
                    InkQuadPrimitive q = geo.Quads[i];
                    sb.Append(CultureInfo.InvariantCulture, $"{q.V0.X:F2} {q.V0.Y:F2} m {q.V1.X:F2} {q.V1.Y:F2} l {q.V2.X:F2} {q.V2.Y:F2} l {q.V3.X:F2} {q.V3.Y:F2} l h ");
                }

                for (int i = 0; i < geo.Wedges.Count; i++)
                {
                    InkTrianglePrimitive w = geo.Wedges[i];
                    sb.Append(CultureInfo.InvariantCulture, $"{w.V0.X:F2} {w.V0.Y:F2} m {w.V1.X:F2} {w.V1.Y:F2} l {w.V2.X:F2} {w.V2.Y:F2} l h ");
                }

                sb.Append("f ");
            }
            else
            {
                IReadOnlyList<PdfInkSample> pts = stroke.Samples;
                if (pts.Count == 1)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"{pts[0].X:F2} {pts[0].Y:F2} m {(pts[0].X + 0.1f):F2} {pts[0].Y:F2} l S ");
                }
                else
                {
                    List<InkCubicSegment> segments = BuildUniformCubicCurve(pts, unitScale: 1.0f);
                    if (segments.Count > 0)
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"{segments[0].P0.X:F2} {segments[0].P0.Y:F2} m ");
                        for (int i = 0; i < segments.Count; i++)
                        {
                            InkCubicSegment seg = segments[i];
                            sb.Append(CultureInfo.InvariantCulture, $"{seg.C1.X:F2} {seg.C1.Y:F2} {seg.C2.X:F2} {seg.C2.Y:F2} {seg.P3.X:F2} {seg.P3.Y:F2} c ");
                        }

                        sb.Append("S ");
                    }
                }
            }
        }

        sb.Append('Q');
        return sb.ToString();
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="annotation"/> is a freehand ink drawing
    /// (excluding geometric <c>Line</c>/<c>Arrow</c> annotations that also store <c>/InkList</c> geometry).
    /// </summary>
    public static bool IsFreehandInk(PdfAnnotationInfo annotation)
        => annotation.Subtype == PdfAnnotationSubtype.Ink &&
           !string.Equals(annotation.Subject, "Line", StringComparison.OrdinalIgnoreCase) &&
           !string.Equals(annotation.Subject, "Arrow", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Serializes per-vertex stylus pressure values into a compact PDF dictionary string (<c>/WinPDFInk</c>).
    /// Returns an empty string when no stroke uses pressure variation.
    /// </summary>
    public static string SerializePressureMetadata(IReadOnlyList<PdfInkStrokeData> strokes)
    {
        bool anyPressure = false;
        for (int s = 0; s < strokes.Count; s++)
        {
            if (strokes[s].HasPressureVariation && strokes[s].Samples.Count > 0)
            {
                anyPressure = true;
                break;
            }
        }

        if (!anyPressure)
        {
            return string.Empty;
        }

        StringBuilder sb = new(256);
        sb.Append("v1|");
        for (int s = 0; s < strokes.Count; s++)
        {
            if (s > 0)
            {
                sb.Append(';');
            }

            PdfInkStrokeData stroke = strokes[s];
            if (!stroke.HasPressureVariation)
            {
                sb.Append('-');
                continue;
            }

            for (int i = 0; i < stroke.Samples.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                float p = Math.Clamp(stroke.Samples[i].Pressure, 0.04f, 1.0f);
                sb.Append(CultureInfo.InvariantCulture, $"{p:F3}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Parses per-stroke pressure lists serialized by <see cref="SerializePressureMetadata"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<float>>? TryParsePressureMetadata(string? raw, int expectedStrokeCount)
    {
        if (string.IsNullOrWhiteSpace(raw) || expectedStrokeCount <= 0 || !raw.StartsWith("v1|", StringComparison.Ordinal))
        {
            return null;
        }

        string body = raw[3..];
        string[] strokeTokens = body.Split(';');
        if (strokeTokens.Length != expectedStrokeCount)
        {
            return null;
        }

        List<IReadOnlyList<float>> result = new(strokeTokens.Length);
        bool anyValid = false;
        for (int s = 0; s < strokeTokens.Length; s++)
        {
            string tok = strokeTokens[s].Trim();
            if (tok == "-" || string.IsNullOrEmpty(tok))
            {
                result.Add(Array.Empty<float>());
                continue;
            }

            string[] parts = tok.Split(',');
            float[] pressures = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float val) || !float.IsFinite(val))
                {
                    return null;
                }

                pressures[i] = Math.Clamp(val, 0.04f, 1.0f);
            }

            result.Add(pressures);
            anyValid = true;
        }

        return anyValid ? result : null;
    }

    /// <summary>
    /// Combines <see cref="PdfAnnotationInfo.Strokes"/> and <see cref="PdfAnnotationInfo.InkPressures"/>
    /// into full <see cref="PdfInkStrokeData"/> entries.
    /// </summary>
    public static List<PdfInkStrokeData> ExtractInkStrokeData(PdfAnnotationInfo annotation)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        IReadOnlyList<IReadOnlyList<Vector2>>? rawStrokes = annotation.Strokes;
        if (rawStrokes is null || rawStrokes.Count == 0)
        {
            return [];
        }

        List<PdfInkStrokeData> output = new(rawStrokes.Count);
        IReadOnlyList<IReadOnlyList<float>>? pressureLists = annotation.InkPressures;
        for (int s = 0; s < rawStrokes.Count; s++)
        {
            IReadOnlyList<Vector2> pts = rawStrokes[s];
            if (pts.Count == 0)
            {
                continue;
            }

            IReadOnlyList<float>? pList = pressureLists is not null && s < pressureLists.Count ? pressureLists[s] : null;
            bool hasPressure = pList is not null && pList.Count == pts.Count;
            List<PdfInkSample> samples = new(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                float p = hasPressure ? pList![i] : 0.5f;
                samples.Add(new PdfInkSample(pts[i].X, pts[i].Y, p));
            }

            output.Add(new PdfInkStrokeData(samples, hasPressure));
        }

        return output;
    }

    /// <summary>
    /// Converts <see cref="PdfInkStrokeData"/> entries back into point arrays for <see cref="PdfAnnotationInfo.Strokes"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Vector2>> ToVectorStrokes(IReadOnlyList<PdfInkStrokeData> strokes)
    {
        List<IReadOnlyList<Vector2>> list = new(strokes.Count);
        for (int s = 0; s < strokes.Count; s++)
        {
            IReadOnlyList<PdfInkSample> samples = strokes[s].Samples;
            Vector2[] arr = new Vector2[samples.Count];
            for (int i = 0; i < samples.Count; i++)
            {
                arr[i] = new Vector2(samples[i].X, samples[i].Y);
            }

            list.Add(arr);
        }

        return list;
    }

    /// <summary>
    /// Converts <see cref="PdfInkStrokeData"/> entries back into pressure arrays for <see cref="PdfAnnotationInfo.InkPressures"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<float>>? ToPressureLists(IReadOnlyList<PdfInkStrokeData> strokes)
    {
        bool anyPressure = false;
        List<IReadOnlyList<float>> list = new(strokes.Count);
        for (int s = 0; s < strokes.Count; s++)
        {
            PdfInkStrokeData st = strokes[s];
            if (st.HasPressureVariation && st.Samples.Count > 0)
            {
                anyPressure = true;
                float[] pArr = new float[st.Samples.Count];
                for (int i = 0; i < st.Samples.Count; i++)
                {
                    pArr[i] = st.Samples[i].Pressure;
                }

                list.Add(pArr);
            }
            else
            {
                list.Add(Array.Empty<float>());
            }
        }

        return anyPressure ? list : null;
    }

    /// <summary>
    /// Partially erases the portions of <paramref name="strokes"/> covered by the capsule <c>(segA, segB, eraserRadiusPt)</c>,
    /// splitting affected strokes cleanly while preserving stylus pressure metadata on surviving segments.
    /// </summary>
    /// <returns>The surviving strokes (empty if the entire ink drawing was erased).</returns>
    public static List<PdfInkStrokeData> ErasePointFromStrokes(
        IReadOnlyList<PdfInkStrokeData> strokes,
        Vector2 segA,
        Vector2 segB,
        float eraserRadiusPt,
        out bool modified)
    {
        ArgumentNullException.ThrowIfNull(strokes);
        modified = false;

        List<PdfInkStrokeData> result = new(strokes.Count);
        float effectiveRadius = MathF.Max(1.0f, eraserRadiusPt);
        float threshSq = effectiveRadius * effectiveRadius;
        float dotThreshSq = (effectiveRadius + 1.25f) * (effectiveRadius + 1.25f);
        float envMinX = MathF.Min(segA.X, segB.X) - effectiveRadius - 2f;
        float envMaxX = MathF.Max(segA.X, segB.X) + effectiveRadius + 2f;
        float envMinY = MathF.Min(segA.Y, segB.Y) - effectiveRadius - 2f;
        float envMaxY = MathF.Max(segA.Y, segB.Y) + effectiveRadius + 2f;
        float maxStep = Math.Clamp(effectiveRadius * 0.35f, 0.75f, 1.35f);

        for (int s = 0; s < strokes.Count; s++)
        {
            PdfInkStrokeData stroke = strokes[s];
            IReadOnlyList<PdfInkSample> samples = stroke.Samples;
            if (samples.Count == 0)
            {
                modified = true;
                continue;
            }

            if (samples.Count == 1)
            {
                float dSq = PointToSegmentDistanceSquared(samples[0].X, samples[0].Y, segA.X, segA.Y, segB.X, segB.Y);
                if (dSq <= dotThreshSq)
                {
                    modified = true;
                }
                else
                {
                    result.Add(stroke);
                }

                continue;
            }

            // Quick stroke bounding box rejection.
            float sMinX = float.MaxValue;
            float sMinY = float.MaxValue;
            float sMaxX = float.MinValue;
            float sMaxY = float.MinValue;
            for (int i = 0; i < samples.Count; i++)
            {
                sMinX = MathF.Min(sMinX, samples[i].X);
                sMinY = MathF.Min(sMinY, samples[i].Y);
                sMaxX = MathF.Max(sMaxX, samples[i].X);
                sMaxY = MathF.Max(sMaxY, samples[i].Y);
            }

            if (sMaxX < envMinX || sMinX > envMaxX || sMaxY < envMinY || sMinY > envMaxY)
            {
                result.Add(stroke);
                continue;
            }

            // Densify segments so fast strokes still split smoothly right at the eraser boundary.
            List<PdfInkSample> dense = new(samples.Count * 2);
            dense.Add(samples[0]);
            for (int i = 0; i < samples.Count - 1; i++)
            {
                PdfInkSample p0 = samples[i];
                PdfInkSample p1 = samples[i + 1];
                float dx = p1.X - p0.X;
                float dy = p1.Y - p0.Y;
                float len = MathF.Sqrt((dx * dx) + (dy * dy));
                int steps = Math.Clamp((int)MathF.Ceiling(len / maxStep), 1, 128);
                for (int k = 1; k <= steps; k++)
                {
                    float t = (float)k / steps;
                    dense.Add(new PdfInkSample(
                        p0.X + (dx * t),
                        p0.Y + (dy * t),
                        p0.Pressure + ((p1.Pressure - p0.Pressure) * t)));
                }
            }

            bool[] hit = new bool[dense.Count];
            bool anyHit = false;
            for (int i = 0; i < dense.Count; i++)
            {
                PdfInkSample p = dense[i];
                if (PointToSegmentDistanceSquared(p.X, p.Y, segA.X, segA.Y, segB.X, segB.Y) <= threshSq)
                {
                    hit[i] = true;
                    anyHit = true;
                }
            }

            if (!anyHit)
            {
                result.Add(stroke);
                continue;
            }

            modified = true;
            int idx = 0;
            while (idx < dense.Count)
            {
                if (hit[idx])
                {
                    idx++;
                    continue;
                }

                int start = idx;
                while (idx < dense.Count && !hit[idx])
                {
                    idx++;
                }

                int end = idx - 1; // inclusive
                List<PdfInkSample> run = new((end - start) + 3);
                if (start > 0 && hit[start - 1])
                {
                    run.Add(FindCutBoundarySample(dense[start], dense[start - 1], segA, segB, effectiveRadius));
                }

                double arcLen = 0.0;
                for (int r = start; r <= end; r++)
                {
                    if (run.Count > 0)
                    {
                        PdfInkSample prev = run[^1];
                        arcLen += double.Hypot(dense[r].X - prev.X, dense[r].Y - prev.Y);
                    }

                    run.Add(dense[r]);
                }

                if (end + 1 < dense.Count && hit[end + 1])
                {
                    PdfInkSample exitSample = FindCutBoundarySample(dense[end], dense[end + 1], segA, segB, effectiveRadius);
                    if (run.Count > 0)
                    {
                        PdfInkSample prev = run[^1];
                        arcLen += double.Hypot(exitSample.X - prev.X, exitSample.Y - prev.Y);
                    }

                    run.Add(exitSample);
                }

                // Drop microscopic cut specks shorter than 1.25 pt.
                if (arcLen >= 1.25 || (start == 0 && end == dense.Count - 1))
                {
                    List<PdfInkSample> simplified = run.Count > 2
                        ? SimplifySamples(run, epsilon: 0.08f, preservePressure: stroke.HasPressureVariation)
                        : run;
                    if (simplified.Count > 0)
                    {
                        result.Add(new PdfInkStrokeData(simplified, stroke.HasPressureVariation));
                    }
                }
            }
        }

        return result;
    }

    private static PdfInkSample FindCutBoundarySample(
        PdfInkSample outside,
        PdfInkSample inside,
        Vector2 segA,
        Vector2 segB,
        float radius)
    {
        float radiusSq = radius * radius;
        float lo = 0f; // outside
        float hi = 1f; // inside
        for (int iter = 0; iter < 6; iter++)
        {
            float mid = (lo + hi) * 0.5f;
            float mx = outside.X + ((inside.X - outside.X) * mid);
            float my = outside.Y + ((inside.Y - outside.Y) * mid);
            if (PointToSegmentDistanceSquared(mx, my, segA.X, segA.Y, segB.X, segB.Y) <= radiusSq)
            {
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }

        return new PdfInkSample(
            outside.X + ((inside.X - outside.X) * lo),
            outside.Y + ((inside.Y - outside.Y) * lo),
            outside.Pressure + ((inside.Pressure - outside.Pressure) * lo));
    }

    /// <summary>
    /// Tests whether an eraser brush segment <c>(segA, segB)</c> in PDF user space intersects <paramref name="annotation"/>.
    /// Uses precise polyline hit-testing for ink/line/arrow strokes and hollow-perimeter testing for large unfilled shapes.
    /// </summary>
    /// <param name="annotation">Candidate annotation.</param>
    /// <param name="segA">Eraser segment start in PDF points.</param>
    /// <param name="segB">Eraser segment end in PDF points.</param>
    /// <param name="eraserRadiusPt">Eraser tip radius in PDF points.</param>
    /// <param name="eraserMode">Active eraser mode (<see cref="PdfEraserMode.Stroke"/> or <see cref="PdfEraserMode.Point"/>).</param>
    /// <returns><see langword="true"/> if the eraser touches the annotation.</returns>
    public static bool IntersectsAnnotation(
        PdfAnnotationInfo annotation,
        Vector2 segA,
        Vector2 segB,
        float eraserRadiusPt,
        PdfEraserMode eraserMode = PdfEraserMode.Stroke)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        if (annotation.IsSignatureWidget)
        {
            return false;
        }

        if (eraserMode == PdfEraserMode.Point && !IsFreehandInk(annotation))
        {
            return false;
        }

        float pad = eraserMode == PdfEraserMode.Point
            ? MathF.Max(1.0f, eraserRadiusPt)
            : MathF.Max(1.5f, eraserRadiusPt + MathF.Max(1.0f, annotation.BorderWidthPt * 0.5f));
        float minX = MathF.Min(segA.X, segB.X) - pad;
        float maxX = MathF.Max(segA.X, segB.X) + pad;
        float minY = MathF.Min(segA.Y, segB.Y) - pad;
        float maxY = MathF.Max(segA.Y, segB.Y) + pad;

        PdfRect b = annotation.Bounds;
        if (maxX < b.Left || minX > b.Right || maxY < b.Bottom || minY > b.Top)
        {
            return false;
        }

        // Prefer exact stroke polyline intersection for Ink / Line / Arrow / PolyLine annotations.
        if (annotation.Strokes is { Count: > 0 } strokes)
        {
            float threshSq = pad * pad;
            for (int s = 0; s < strokes.Count; s++)
            {
                IReadOnlyList<Vector2> stroke = strokes[s];
                if (stroke.Count == 0)
                {
                    continue;
                }

                if (stroke.Count == 1)
                {
                    if (PointToSegmentDistanceSquared(stroke[0].X, stroke[0].Y, segA.X, segA.Y, segB.X, segB.Y) <= threshSq)
                    {
                        return true;
                    }

                    continue;
                }

                for (int i = 0; i < stroke.Count - 1; i++)
                {
                    if (SegmentToSegmentDistanceSquared(segA, segB, stroke[i], stroke[i + 1]) <= threshSq)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // Text markups: test individual quad rectangles.
        if (annotation.QuadRects is { Count: > 0 } quads)
        {
            for (int i = 0; i < quads.Count; i++)
            {
                if (SegmentIntersectsRect(segA, segB, quads[i], eraserRadiusPt))
                {
                    return true;
                }
            }

            return false;
        }

        // Large hollow Rectangle/Ellipse shapes: require touching the stroke border so erasing ink inside a box doesn't delete the box.
        if (annotation.Subtype is PdfAnnotationSubtype.Square or PdfAnnotationSubtype.Circle &&
            annotation.InteriorColor is null &&
            b.Width > 44f &&
            b.Height > 44f)
        {
            float threshSq = pad * pad;
            if (annotation.Subtype == PdfAnnotationSubtype.Square)
            {
                Vector2 bl = new(b.Left, b.Bottom);
                Vector2 br = new(b.Right, b.Bottom);
                Vector2 tr = new(b.Right, b.Top);
                Vector2 tl = new(b.Left, b.Top);
                return SegmentToSegmentDistanceSquared(segA, segB, bl, br) <= threshSq ||
                       SegmentToSegmentDistanceSquared(segA, segB, br, tr) <= threshSq ||
                       SegmentToSegmentDistanceSquared(segA, segB, tr, tl) <= threshSq ||
                       SegmentToSegmentDistanceSquared(segA, segB, tl, bl) <= threshSq;
            }

            // Approximate ellipse perimeter with 24 segments.
            float cx = (b.Left + b.Right) * 0.5f;
            float cy = (b.Bottom + b.Top) * 0.5f;
            float rx = b.Width * 0.5f;
            float ry = b.Height * 0.5f;
            const int segs = 24;
            Vector2 prev = new(cx + rx, cy);
            for (int i = 1; i <= segs; i++)
            {
                float angle = (MathF.Tau * i) / segs;
                Vector2 next = new(cx + (MathF.Cos(angle) * rx), cy + (MathF.Sin(angle) * ry));
                if (SegmentToSegmentDistanceSquared(segA, segB, prev, next) <= threshSq)
                {
                    return true;
                }

                prev = next;
            }

            return false;
        }

        return SegmentIntersectsRect(segA, segB, b, eraserRadiusPt);
    }

    private static int LengthOrCount(this IReadOnlyList<PdfInkSample> list) => list.Count;

    private static List<PdfInkSample> DeduplicateNearPointsPreserveEndpoints(IReadOnlyList<PdfInkSample> samples, float minDist)
    {
        int count = samples.Count;
        List<PdfInkSample> clean = new(count);
        float minDistSq = minDist * minDist;
        for (int i = 0; i < count; i++)
        {
            PdfInkSample s = samples[i];
            if (clean.Count == 0)
            {
                clean.Add(s);
                continue;
            }

            bool isLast = i == count - 1;
            PdfInkSample prev = clean[^1];
            float dx = s.X - prev.X;
            float dy = s.Y - prev.Y;
            float distSq = (dx * dx) + (dy * dy);
            if (distSq >= minDistSq)
            {
                clean.Add(s);
            }
            else if (isLast && clean.Count >= 2 && distSq > 1e-6f)
            {
                clean.Add(s);
            }
            else if (s.Pressure > prev.Pressure)
            {
                clean[^1] = new PdfInkSample(prev.X, prev.Y, s.Pressure);
            }
        }

        return clean;
    }

    private static List<PdfInkSample> DeduplicateNearPoints(IReadOnlyList<PdfInkSample> samples, float minDist)
    {
        List<PdfInkSample> clean = new(samples.Count);
        float minDistSq = minDist * minDist;
        for (int i = 0; i < samples.Count; i++)
        {
            PdfInkSample s = samples[i];
            if (clean.Count == 0)
            {
                clean.Add(s);
                continue;
            }

            PdfInkSample prev = clean[^1];
            float dx = s.X - prev.X;
            float dy = s.Y - prev.Y;
            if ((dx * dx) + (dy * dy) >= minDistSq)
            {
                clean.Add(s);
            }
            else if (s.Pressure > prev.Pressure)
            {
                clean[^1] = new PdfInkSample(prev.X, prev.Y, s.Pressure);
            }
        }

        return clean;
    }

    private static List<Vector2> BuildCirclePolygon(float cx, float cy, float radius, int segments)
    {
        List<Vector2> pts = new(segments);
        for (int i = 0; i < segments; i++)
        {
            float angle = (MathF.Tau * i) / segments;
            pts.Add(new Vector2(cx + (MathF.Cos(angle) * radius), cy + (MathF.Sin(angle) * radius)));
        }

        return pts;
    }

    private static Vector2 NormalizeSafe(Vector2 v)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : Vector2.UnitX;
    }

    private static float PointToSegmentDistanceSquared(float px, float py, float ax, float ay, float bx, float by)
    {
        float abx = bx - ax;
        float aby = by - ay;
        float lenSq = (abx * abx) + (aby * aby);
        if (lenSq <= 1e-8f)
        {
            float dx0 = px - ax;
            float dy0 = py - ay;
            return (dx0 * dx0) + (dy0 * dy0);
        }

        float t = Math.Clamp((((px - ax) * abx) + ((py - ay) * aby)) / lenSq, 0f, 1f);
        float projX = ax + (t * abx);
        float projY = ay + (t * aby);
        float dx = px - projX;
        float dy = py - projY;
        return (dx * dx) + (dy * dy);
    }

    private static float SegmentToSegmentDistanceSquared(Vector2 a1, Vector2 a2, Vector2 b1, Vector2 b2)
    {
        if (SegmentsIntersect(a1, a2, b1, b2))
        {
            return 0f;
        }

        float d1 = PointToSegmentDistanceSquared(a1.X, a1.Y, b1.X, b1.Y, b2.X, b2.Y);
        float d2 = PointToSegmentDistanceSquared(a2.X, a2.Y, b1.X, b1.Y, b2.X, b2.Y);
        float d3 = PointToSegmentDistanceSquared(b1.X, b1.Y, a1.X, a1.Y, a2.X, a2.Y);
        float d4 = PointToSegmentDistanceSquared(b2.X, b2.Y, a1.X, a1.Y, a2.X, a2.Y);
        return MathF.Min(MathF.Min(d1, d2), MathF.Min(d3, d4));
    }

    private static bool SegmentsIntersect(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4)
    {
        float d1 = Cross(p3, p4, p1);
        float d2 = Cross(p3, p4, p2);
        float d3 = Cross(p1, p2, p3);
        float d4 = Cross(p1, p2, p4);

        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
            ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
        {
            return true;
        }

        return false;
    }

    private static float Cross(Vector2 a, Vector2 b, Vector2 c)
        => ((b.X - a.X) * (c.Y - a.Y)) - ((b.Y - a.Y) * (c.X - a.X));

    private static bool SegmentIntersectsRect(Vector2 a, Vector2 b, PdfRect rect, float pad)
    {
        float left = rect.Left - pad;
        float right = rect.Right + pad;
        float bottom = rect.Bottom - pad;
        float top = rect.Top + pad;

        if ((a.X >= left && a.X <= right && a.Y >= bottom && a.Y <= top) ||
            (b.X >= left && b.X <= right && b.Y >= bottom && b.Y <= top))
        {
            return true;
        }

        Vector2 bl = new(left, bottom);
        Vector2 br = new(right, bottom);
        Vector2 tr = new(right, top);
        Vector2 tl = new(left, top);
        return SegmentsIntersect(a, b, bl, br) ||
               SegmentsIntersect(a, b, br, tr) ||
               SegmentsIntersect(a, b, tr, tl) ||
               SegmentsIntersect(a, b, tl, bl);
    }
}
