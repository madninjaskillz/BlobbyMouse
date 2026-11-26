// Renderer: turns a cursor sprite into the final pointer frame (premultiplied BGRA): glass refraction
// with frost / bevel / outline, jelly bend, Pointy-mode rotation and the drop shadow. It owns no
// windows; the caller supplies the background (cap*) and copies `frame` wherever it wants. The live
// overlay uses one instance, the settings preview another.
using System;
using System.Collections.Generic;
using System.Drawing;

class Renderer
{
    public Config cfg;
    public float scale = 1;            // monitor DPI / 96 (shadow, frost, drips, speeds)
    public float unit = 1;             // sprite size / 32: how big the drawn pointer is
    // the shape currently in use (one of the cached rotations)
    public int[] spr, src, frame;
    public int sw, sh, hx, hy, margin, bx0, bx1, by0, by1, maxOffBound;
    public float L = 32, maxBend;
    public List<PointF> anchors = new List<PointF>();
    public List<float> anchorWeights = new List<float>();
    public bool glassOn, pointy;
    int[] glassImg, gIdx, gOff, gMul, gAdd, gCov; float[] gBend;
    // background under the window: cap covers the screen rect (capX, capY, capW, capH)
    public int[] cap; public int capX, capY, capW, capH;
    // motion state
    public float bendX, bendY, bendVX, bendVY, angle, angleV, angleTarget;
    double lastAimT = -100;
    float dirX, dirY;                  // Pointy: smoothed motion vector
    float axis;                        // natural tail->tip direction of the unrotated sprite (radians)
    int angleStep = int.MinValue;
    // unrotated sprite (for Pointy mode: centred on a square canvas so every rotation fits)
    int[] baseSpr; int bw, bh, bhx, bhy;
    int[] raw; int rw, rh, rx, ry; float rk;   // Pointy mode: the unscaled original

    class Shape
    {
        public int[] spr, glassImg, gIdx, gOff, gMul, gAdd, gCov; public float[] gBend;
        public int bx0, bx1, by0, by1;
        public List<PointF> anchors = new List<PointF>(); public List<float> anchorWeights = new List<float>();
    }
    readonly Dictionary<int, Shape> shapes = new Dictionary<int, Shape>();
    public const int Steps = 72;       // Pointy rotation is quantised to 5 degree steps (cached tables)

    public int W { get { return sw + 2 * margin; } }
    public int H { get { return sh + 2 * margin; } }

    // px: the cursor bitmap at its own size (hotspot x, y); k: how much to enlarge it.
    public void Load(int[] px, int w, int h, int x, int y, float k, float dpiScale, float sizeUnit, bool glassAvailable, bool rotatable)
    {
        scale = dpiScale; unit = sizeUnit;
        shapes.Clear(); angleStep = int.MinValue;
        glassOn = glassAvailable && cfg.Glass;
        pointy = rotatable && cfg.Pointy;
        if (pointy)
        {
            // every rotation is resampled straight from the small original (scale + rotate in one
            // smooth pass), so edges stay clean at any angle; the canvas is a square around the tip
            raw = px; rw = w; rh = h; rx = x; ry = y; rk = k;
            double cx = 0, cy = 0, aw = 0, r2 = 0;
            for (int j = 0; j < h; j++) for (int i = 0; i < w; i++)
            {
                int a = (int)((uint)px[j * w + i] >> 24);
                if (a == 0) continue;
                cx += (i + 0.5) * a; cy += (j + 0.5) * a; aw += a;
                r2 = Math.Max(r2, (i + 1 - x) * (i + 1 - x) + (j + 1 - y) * (j + 1 - y));
            }
            if (aw > 0) { cx /= aw; cy /= aw; axis = (float)Math.Atan2(y - cy, x - cx); }
            int c = (int)Math.Ceiling(Math.Sqrt(r2) * k) + 3, S = 2 * c + 1;
            bw = bh = S; bhx = bhy = c;
            baseSpr = RotScale(0);
        }
        else
        {
            BlobbyMouse.PrepareSprite(ref px, ref w, ref h, ref x, ref y, k);
            baseSpr = px; bw = w; bh = h; bhx = x; bhy = y; angle = angleV = angleTarget = 0;
        }
        sw = bw; sh = bh; hx = bhx; hy = bhy;

        // characteristic length = farthest opaque pixel from the hotspot (rotation invariant)
        L = 1;
        for (int j = 0; j < bh; j++) for (int i = 0; i < bw; i++)
            if (((uint)baseSpr[j * bw + i] >> 24) > 140) L = Math.Max(L, (float)Math.Sqrt((i - bhx) * (i - bhx) + (j - bhy) * (j - bhy)));
        maxBend = 0.6f * L * Math.Min(cfg.BendStrength, 2f);
        margin = (int)Math.Ceiling((cfg.Bend ? maxBend * 1.3f : 0) + (cfg.Drips ? 8 * DripRadius() : 0)) + 2
                 + (cfg.Shadow ? ShadowOff() + 2 * ShadowRad() + 2 : 0);
        frame = new int[W * H];
        float kr = 3.5f * unit / 2 * cfg.GlassStrength;
        maxOffBound = (int)Math.Ceiling(3 * kr * 1.24f) + 2;   // refraction reach (see BuildGlass)
        Use(pointy ? StepOf(angle) : 0);
    }

    // ---- Pointy mode ----------------------------------------------------------------------
    static float Wrap(float a)
    {
        while (a > Math.PI) a -= (float)(2 * Math.PI);
        while (a <= -Math.PI) a += (float)(2 * Math.PI);
        return a;
    }
    static int StepOf(float a)
    {
        int s = (int)Math.Round(a / (2 * Math.PI) * Steps) % Steps;
        return s < 0 ? s + Steps : s;
    }

    // Advances the jelly-bend and Pointy springs. Returns true if the rotation step changed.
    public bool Step(float dt, double t, float velX, float velY, float speed)
    {
        if (cfg.Bend && maxBend > 0)
        {
            float tx = 0, ty = 0;
            if (speed > 1)
            {
                float mag = maxBend * (float)Math.Tanh(speed * 0.012f * cfg.BendStrength / maxBend);
                tx = -velX / speed * mag; ty = -velY / speed * mag;
            }
            const float K = 220, D = 10.5f;
            bendVX += (K * (tx - bendX) - D * bendVX) * dt; bendVY += (K * (ty - bendY) - D * bendVY) * dt;
            bendX += bendVX * dt; bendY += bendVY * dt;
            float m = (float)Math.Sqrt(bendX * bendX + bendY * bendY), lim = maxBend * 1.25f;
            if (m > lim) { bendX *= lim / m; bendY *= lim / m; }
            if (m < 0.2f && Math.Abs(bendVX) + Math.Abs(bendVY) < 3 && speed < 5) bendX = bendY = bendVX = bendVY = 0;
        }
        else bendX = bendY = bendVX = bendVY = 0;

        if (!pointy) return false;
        // towed by the tip: aim the tail->tip axis along the motion (ignoring slow jitter), then a
        // damped spring swings the body there with a little overshoot
        // (smoothing averages the motion vector over up to ~0.35 s so wiggly paths don't flip it)
        float tau = cfg.PointySmoothing * 0.35f, f = tau > 0 ? 1 - (float)Math.Exp(-dt / tau) : 1;
        dirX += (velX - dirX) * f; dirY += (velY - dirY) * f;
        if (speed > cfg.PointyMinSpeed * scale && dirX * dirX + dirY * dirY > 1e-6f)
        {
            float dir = (float)Math.Atan2(dirY, dirX) + (cfg.PointyTip == "tail" ? (float)Math.PI : 0);
            float lim = cfg.PointyMaxAngle * (float)Math.PI / 180;
            angleTarget = Math.Max(-lim, Math.Min(lim, Wrap(dir - axis) * cfg.PointyAmount));
            lastAimT = t;
        }
        else if (cfg.PointyReturn && t - lastAimT > cfg.PointyReturnSeconds) angleTarget = 0;
        float d = Wrap(angleTarget - angle);
        // spring: stiffness sets the swing speed (1 = K 90), wobble the damping (0 = critically damped)
        float Kp = 90f * cfg.PointyStiffness * cfg.PointyStiffness, zeta = 1 - 0.95f * cfg.PointyWobble;
        float h = Math.Min(dt, 0.4f / (float)Math.Sqrt(Kp));   // keep the integration stable when very stiff
        for (float done = 0; done < dt - 1e-6f; done += h)
        {
            float step = Math.Min(h, dt - done);
            d = Wrap(angleTarget - angle);
            angleV += (Kp * d - 2 * zeta * (float)Math.Sqrt(Kp) * angleV) * step;
            angle = Wrap(angle + angleV * step);
        }
        if (Math.Abs(d) < 0.002f && Math.Abs(angleV) < 0.02f) angleV = 0;
        int s = StepOf(angle);
        if (s == angleStep) return false;
        Use(s);
        return true;
    }

    public void ResetMotion() { bendX = bendY = bendVX = bendVY = 0; angleV = 0; dirX = dirY = 0; }

    void Use(int step)
    {
        Shape s;
        if (!shapes.TryGetValue(step, out s)) { s = Build(step); shapes[step] = s; }
        angleStep = step;
        spr = src = s.spr; bx0 = s.bx0; bx1 = s.bx1; by0 = s.by0; by1 = s.by1;
        anchors = s.anchors; anchorWeights = s.anchorWeights;
        glassImg = s.glassImg; gIdx = s.gIdx; gOff = s.gOff; gMul = s.gMul; gAdd = s.gAdd; gCov = s.gCov; gBend = s.gBend;
    }

    Shape Build(int step)
    {
        var s = new Shape();
        s.spr = step == 0 ? baseSpr : RotScale((float)(step * 2 * Math.PI / Steps));
        int[] px = s.spr; int w = bw, h = bh;
        s.bx0 = w; s.bx1 = 0; s.by0 = h; s.by1 = 0;
        for (int cy = 0; cy < h; cy++) for (int cx = 0; cx < w; cx++)
            if (px[cy * w + cx] != 0) { s.bx0 = Math.Min(s.bx0, cx); s.bx1 = Math.Max(s.bx1, cx + 1); s.by0 = Math.Min(s.by0, cy); s.by1 = Math.Max(s.by1, cy + 1); }
        if (s.bx1 == 0) { s.bx0 = s.by0 = 0; s.bx1 = w; s.by1 = h; }
        // drips hang off the lowest edges
        for (int cx = 0; cx < w; cx++)
        {
            int bottom = -1;
            for (int cy = 0; cy < h; cy++) if (((uint)px[cy * w + cx] >> 24) > 140) bottom = cy;
            if (bottom < 0) continue;
            s.anchors.Add(new PointF(cx + 0.5f, bottom + 0.5f - 1.2f * scale));
            s.anchorWeights.Add((float)Math.Pow(Math.Max(0.05, (bottom - bhy + 1.0) / h), 6));
        }
        if (glassOn) BuildGlass(s);
        return s;
    }

    // The original cursor enlarged by rk and rotated by a about its hotspot, onto the square canvas
    // (hotspot at bhx, bhy). Bilinear, then the alpha ramp is tightened back to ~1.5 px so the
    // enlarged edge stays sharp instead of a soft blur.
    int[] RotScale(float a)
    {
        int[] px = raw; int w = rw, h = rh;
        var o = new int[bw * bh];
        float c = (float)Math.Cos(a), s = (float)Math.Sin(a), inv = 1 / rk, sharp = Math.Max(1, rk * 0.65f);
        for (int y = 0; y < bh; y++) for (int x = 0; x < bw; x++)
        {
            float dx = x + 0.5f - bhx, dy = y + 0.5f - bhy;
            float sx = (c * dx + s * dy) * inv + rx - 0.5f, sy = (-s * dx + c * dy) * inv + ry - 0.5f;   // inverse map
            if (sx <= -1 || sy <= -1 || sx >= w || sy >= h) continue;
            int x0 = (int)Math.Floor(sx), y0 = (int)Math.Floor(sy);
            float fx = sx - x0, fy = sy - y0;
            uint p00 = Get(px, w, h, x0, y0), p10 = Get(px, w, h, x0 + 1, y0), p01 = Get(px, w, h, x0, y0 + 1), p11 = Get(px, w, h, x0 + 1, y0 + 1);
            if ((p00 | p10 | p01 | p11) == 0) continue;
            uint res = 0;
            for (int sh = 0; sh < 32; sh += 8)
            {
                float v = ((p00 >> sh) & 255) * (1 - fx) * (1 - fy) + ((p10 >> sh) & 255) * fx * (1 - fy)
                        + ((p01 >> sh) & 255) * (1 - fx) * fy + ((p11 >> sh) & 255) * fx * fy;
                res |= (uint)Math.Min(255, (int)(v + 0.5f)) << sh;
            }
            int al = (int)(res >> 24);
            if (al == 0) continue;
            int na = Math.Max(0, Math.Min(255, (int)(128 + (al - 128) * sharp)));
            if (na != al)
            {
                if (na == 0) continue;
                float m = (float)na / al;
                uint rr = Math.Min((uint)na, (uint)(((res >> 16) & 255) * m)), gg = Math.Min((uint)na, (uint)(((res >> 8) & 255) * m)), bb = Math.Min((uint)na, (uint)((res & 255) * m));
                res = ((uint)na << 24) | (rr << 16) | (gg << 8) | bb;
            }
            o[y * bw + x] = (int)res;
        }
        return o;
    }
    static uint Get(int[] px, int w, int h, int x, int y) { return (x < 0 || y < 0 || x >= w || y >= h) ? 0 : (uint)px[y * w + x]; }

    // ---- glass ----------------------------------------------------------------------------
    // Treat the shape as a thick lens. A distance-to-edge field gives a rounded dome (steep at the
    // rim, flat in the middle); its slope sets how far each pixel looks sideways into the background
    // (refraction, slightly different per colour channel), and its normal gives a top-left specular
    // highlight and darker edges. A thin dark rim + light inner line keep the outline readable on any
    // background. Per frame this is just table lookups.
    void BuildGlass(Shape s)
    {
        int[] sp = s.spr;
        int w = bw, h = bh, n = w * h;
        var d = new float[n];
        const float INF = 1e6f, D2 = 1.41421f;
        for (int i = 0; i < n; i++) d[i] = ((uint)sp[i] >> 24) >= 128 ? INF : 0;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)       // chamfer distance, forward pass
        {
            int i = y * w + x; if (d[i] == 0) continue;
            float v = d[i];
            v = Math.Min(v, (x > 0 ? d[i - 1] : 0) + 1); v = Math.Min(v, (y > 0 ? d[i - w] : 0) + 1);
            v = Math.Min(v, (x > 0 && y > 0 ? d[i - w - 1] : 0) + D2); v = Math.Min(v, (x < w - 1 && y > 0 ? d[i - w + 1] : 0) + D2);
            d[i] = v;
        }
        for (int y = h - 1; y >= 0; y--) for (int x = w - 1; x >= 0; x--) // backward pass
        {
            int i = y * w + x; if (d[i] == 0) continue;
            float v = d[i];
            v = Math.Min(v, (x < w - 1 ? d[i + 1] : 0) + 1); v = Math.Min(v, (y < h - 1 ? d[i + w] : 0) + 1);
            v = Math.Min(v, (x < w - 1 && y < h - 1 ? d[i + w + 1] : 0) + D2); v = Math.Min(v, (x > 0 && y < h - 1 ? d[i + w - 1] : 0) + D2);
            d[i] = v;
        }
        float R = 1;
        for (int i = 0; i < n; i++) R = Math.Max(R, d[i]);
        R = Math.Min(R, 12 * unit);
        R = Math.Max(1.5f, R * cfg.GlassBevel);                       // bevel width: flat top beyond it
        var hgt = new float[n];
        for (int i = 0; i < n; i++)
        {
            float u = 1 - Math.Min(d[i] / R, 1);
            hgt[i] = d[i] > 0 ? R * (float)Math.Sqrt(1 - u * u) : 0;
        }
        var hs = new float[n];                                        // 3x3 blur for smooth normals
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            int i = y * w + x;
            if (sp[i] == 0 && hgt[i] == 0) { bool any = false; for (int dy = -1; dy <= 1 && !any; dy++) for (int dx = -1; dx <= 1; dx++) { int xx = x + dx, yy = y + dy; if (xx >= 0 && yy >= 0 && xx < w && yy < h && hgt[yy * w + xx] != 0) { any = true; break; } } if (!any) continue; }
            float sum = 0; int c = 0;
            for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            {
                int xx = x + dx, yy = y + dy;
                if (xx >= 0 && yy >= 0 && xx < w && yy < h) { sum += hgt[yy * w + xx]; c++; }
            }
            hs[i] = sum / c;
        }
        float k = 3.5f * unit / 2 * cfg.GlassStrength, rim = Math.Max(1f, 0.6f * unit);
        float lx = -0.5f, ly = -0.7f, lz = 1f, ll = (float)Math.Sqrt(lx * lx + ly * ly + lz * lz);
        float hx_ = lx / ll, hy_ = ly / ll, hz_ = lz / ll + 1, hl = (float)Math.Sqrt(hx_ * hx_ + hy_ * hy_ + hz_ * hz_);
        hx_ /= hl; hy_ /= hl; hz_ /= hl;
        Color tint = cfg.GlassTint; float ta = cfg.GlassTintAmount;
        var idx = new List<int>();
        for (int i = 0; i < n; i++) if (((uint)sp[i] >> 24) > 0) idx.Add(i);
        int m = idx.Count;
        s.gIdx = idx.ToArray(); s.gOff = new int[m * 6]; s.gMul = new int[m]; s.gAdd = new int[m * 3]; s.gCov = new int[m]; s.gBend = new float[m];
        for (int j = 0; j < m; j++)
        {
            int i = s.gIdx[j], x = i % w, y = i / w;
            float gx = ((x < w - 1 ? hs[i + 1] : 0) - (x > 0 ? hs[i - 1] : 0)) / 2;
            float gy = ((y < h - 1 ? hs[i + w] : 0) - (y > 0 ? hs[i - w] : 0)) / 2;
            float gm = (float)Math.Sqrt(gx * gx + gy * gy);
            if (gm > 3) { gx *= 3 / gm; gy *= 3 / gm; }
            for (int ch = 0; ch < 3; ch++)                            // R, G, B refract slightly differently
            {
                float disp = k * (1 + 0.12f * ch);
                s.gOff[j * 6 + ch * 2] = (int)Math.Round(-gx * disp); s.gOff[j * 6 + ch * 2 + 1] = (int)Math.Round(-gy * disp);
            }
            float nx = -gx, ny = -gy, nz = 1, nl = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            nx /= nl; ny /= nl; nz /= nl;
            float ndh = Math.Max(0, nx * hx_ + ny * hy_ + nz * hz_);
            float spec = 0.85f * (float)Math.Pow(ndh, 50) + 0.12f * (float)Math.Pow(ndh, 6);
            float mul = (1 - ta) * (1 - 0.35f * (1 - nz));            // darker towards the steep rim
            float ar = tint.R * ta + 255 * spec, ag = tint.G * ta + 255 * spec, ab = tint.B * ta + 255 * spec;
            float dd = d[i];
            float ol = cfg.GlassOutline;
            if (dd <= rim) { float f = 1 - 0.88f * ol; mul *= f; ar = ar * f + 8 * ol; ag = ag * f + 8 * ol; ab = ab * f + 12 * ol; }   // dark outline
            else if (dd <= rim * 2.2f) { float f = 1 - 0.45f * ol; mul *= f; ar = ar * f + 115 * ol; ag = ag * f + 115 * ol; ab = ab * f + 115 * ol; } // light inner line
            s.gMul[j] = (int)(mul * 256);
            s.gAdd[j * 3] = (int)ar; s.gAdd[j * 3 + 1] = (int)ag; s.gAdd[j * 3 + 2] = (int)ab;
            s.gCov[j] = (int)((uint)sp[i] >> 24);
            s.gBend[j] = Bendiness(x - bhx, y - bhy);
        }
        s.glassImg = new int[n];
    }

    // Frosted glass: box-blur the captured background (2 passes per axis ~ gaussian).
    int[] frostBuf, frostTmp; bool frostOn;
    void Frost()
    {
        int rad = (int)Math.Round(cfg.GlassFrost * 2f * scale);
        if (rad < 1 || cap == null) return;
        int w = capW, h = capH, n = w * h;
        if (frostBuf == null || frostBuf.Length < n) { frostBuf = new int[n]; frostTmp = new int[n]; }
        Array.Copy(cap, frostBuf, n);
        for (int pass = 0; pass < 2; pass++)
        {
            BoxLine(frostBuf, frostTmp, w, h, rad, 1, w);   // horizontal
            BoxLine(frostTmp, frostBuf, h, w, rad, w, 1);   // vertical
        }
    }
    // Blur `len`-long lines (stride `step`), `lines` of them (spaced `lineStep`), src -> dst.
    public static void BoxLine(int[] a, int[] o, int len, int lines, int rad, int step, int lineStep)
    {
        int win = rad * 2 + 1;
        for (int l = 0; l < lines; l++)
        {
            int b0 = l * lineStep, sr = 0, sg = 0, sb = 0;
            for (int k = -rad; k <= rad; k++)
            {
                int px = a[b0 + Math.Min(len - 1, Math.Max(0, k)) * step];
                sr += (px >> 16) & 255; sg += (px >> 8) & 255; sb += px & 255;
            }
            for (int i = 0; i < len; i++)
            {
                o[b0 + i * step] = ((sr / win) << 16) | ((sg / win) << 8) | (sb / win);
                int pa = a[b0 + Math.Min(len - 1, i + rad + 1) * step], pr = a[b0 + Math.Max(0, i - rad) * step];
                sr += ((pa >> 16) & 255) - ((pr >> 16) & 255); sg += ((pa >> 8) & 255) - ((pr >> 8) & 255); sb += (pa & 255) - (pr & 255);
            }
        }
    }

    void ComposeGlass(int offX, int offY)
    {
        int w = sw, baseX = margin + offX, baseY = margin + offY;
        frostOn = (int)Math.Round(cfg.GlassFrost * 2f * scale) >= 1;
        if (frostOn) Frost();
        int[] bg = frostOn && frostBuf != null && frostBuf.Length >= capW * capH ? frostBuf : cap;
        int cw = capW, ch = capH;
        for (int j = 0; j < gIdx.Length; j++)
        {
            int i = gIdx[j], x = i % w + baseX, y = i / w + baseY;
            if (bendX != 0 || bendY != 0) { float s = gBend[j]; x += (int)Math.Round(bendX * s); y += (int)Math.Round(bendY * s); }
            int o = j * 6, mul = gMul[j], cov = gCov[j];
            int r = (Bg(bg, cw, ch, x + gOff[o], y + gOff[o + 1]) >> 16) & 255;
            int g = (Bg(bg, cw, ch, x + gOff[o + 2], y + gOff[o + 3]) >> 8) & 255;
            int b = Bg(bg, cw, ch, x + gOff[o + 4], y + gOff[o + 5]) & 255;
            r = Math.Min(255, (r * mul >> 8) + gAdd[j * 3]); g = Math.Min(255, (g * mul >> 8) + gAdd[j * 3 + 1]); b = Math.Min(255, (b * mul >> 8) + gAdd[j * 3 + 2]);
            glassImg[i] = (cov << 24) | ((r * cov / 255) << 16) | ((g * cov / 255) << 8) | (b * cov / 255);
        }
    }
    static int Bg(int[] bg, int w, int h, int x, int y)
    {
        x = x < 0 ? 0 : x >= w ? w - 1 : x; y = y < 0 ? 0 : y >= h ? h - 1 : y;
        return bg[y * w + x];
    }

    // ---- frame ----------------------------------------------------------------------------
    // offX/offY: window origin minus capture origin. haveCap: cap holds a valid background.
    public void Render(int offX, int offY, bool haveCap)
    {
        int Wd = W, Ht = H;
        src = spr;
        if (glassOn && haveCap && cap != null) { ComposeGlass(offX, offY); src = glassImg; }
        Array.Clear(frame, 0, frame.Length);
        if (bendX == 0 && bendY == 0)
            for (int y = 0; y < sh; y++) Array.Copy(src, y * sw, frame, (y + margin) * Wd + margin, sw);
        else
        {
            // only visit output pixels the displaced sprite can reach
            float smax = 0;
            foreach (var px in new[] { bx0, bx1 }) foreach (var py in new[] { by0, by1 }) smax = Math.Max(smax, Bendiness(px - hx, py - hy));
            float dx = bendX * smax, dy = bendY * smax;
            int x0 = Math.Max(0, (int)(bx0 + Math.Min(0, dx)) + margin - 2), x1 = Math.Min(Wd, (int)(bx1 + Math.Max(0, dx)) + margin + 3);
            int y0 = Math.Max(0, (int)(by0 + Math.Min(0, dy)) + margin - 2), y1 = Math.Min(Ht, (int)(by1 + Math.Max(0, dy)) + margin + 3);
            for (int oy = y0; oy < y1; oy++) for (int ox = x0; ox < x1; ox++)
            {
                // inverse map: src = out - bend * s(src), two fixed-point iterations
                float u = ox - margin - hx, v = oy - margin - hy, su = u, sv = v;
                for (int it = 0; it < 2; it++) { float s = Bendiness(su, sv); su = u - bendX * s; sv = v - bendY * s; }
                frame[oy * Wd + ox] = Sample(su + hx, sv + hy);
            }
        }
        if (cfg.Shadow) AddShadow(Wd, Ht);
    }

    // Soft drop shadow: the frame's own alpha (so it follows bend and rotation), shifted down-right,
    // box-blurred twice (~gaussian) and composited black *behind* the pointer. Only the region
    // around the drawn pixels is processed.
    int[] shBuf, shTmp;
    public int ShadowOff() { return (int)Math.Round(cfg.ShadowOffset * scale); }
    public int ShadowRad() { return Math.Max(1, (int)Math.Round(cfg.ShadowBlur * scale)); }
    void AddShadow(int Wd, int Ht)
    {
        int off = ShadowOff(), rad = ShadowRad();
        // bounding box of drawn pixels
        int x0 = Wd, x1 = -1, y0 = Ht, y1 = -1;
        for (int y = 0; y < Ht; y++)
        {
            int row = y * Wd;
            for (int x = 0; x < Wd; x++) if (frame[row + x] != 0) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; y1 = y; }
        }
        if (x1 < 0) return;
        int pad = 2 * rad + 2;
        int rx0 = Math.Max(0, x0 - pad), ry0 = Math.Max(0, y0 - pad), rx1 = Math.Min(Wd - 1, x1 + off + pad), ry1 = Math.Min(Ht - 1, y1 + off + pad);
        int w = rx1 - rx0 + 1, h = ry1 - ry0 + 1, n = w * h;
        if (shBuf == null || shBuf.Length < n) { shBuf = new int[n]; shTmp = new int[n]; }
        Array.Clear(shBuf, 0, n);
        for (int y = ry0; y <= ry1; y++) for (int x = rx0; x <= rx1; x++)
        {
            int sx = x - off, sy = y - off;
            if (sx >= 0 && sy >= 0) shBuf[(y - ry0) * w + x - rx0] = (int)((uint)frame[sy * Wd + sx] >> 24);
        }
        for (int pass = 0; pass < 2; pass++)
        {
            BoxLine(shBuf, shTmp, w, h, rad, 1, w);
            BoxLine(shTmp, shBuf, h, w, rad, w, 1);
        }
        int op = (int)(cfg.ShadowOpacity * 256);
        for (int y = ry0; y <= ry1; y++) for (int x = rx0; x <= rx1; x++)
        {
            int sa = ((shBuf[(y - ry0) * w + x - rx0] & 255) * op) >> 8;
            if (sa == 0) continue;
            int i = y * Wd + x, px = frame[i], a = (int)((uint)px >> 24);
            if (a == 255) continue;
            int na = a + sa * (255 - a) / 255;
            frame[i] = (na << 24) | (px & 0xFFFFFF);
        }
    }

    // displacement factor: 0 at the hotspot (tip never moves), growing with distance squared
    public float Bendiness(float u, float v) { return Math.Min((u * u + v * v) / (L * L), 2.25f); }

    public PointF Displace(PointF p)
    {
        float s = Bendiness(p.X - hx, p.Y - hy);
        return new PointF(p.X + bendX * s, p.Y + bendY * s);
    }

    int Sample(float x, float y)
    {
        if (x <= -1 || y <= -1 || x >= sw || y >= sh) return 0;
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        float fx = x - x0, fy = y - y0;
        uint p00 = Px(x0, y0), p10 = Px(x0 + 1, y0), p01 = Px(x0, y0 + 1), p11 = Px(x0 + 1, y0 + 1);
        if ((p00 | p10 | p01 | p11) == 0) return 0;
        float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        uint res = 0;
        for (int sh8 = 0; sh8 < 32; sh8 += 8)
        {
            float c = ((p00 >> sh8) & 255) * w00 + ((p10 >> sh8) & 255) * w10 + ((p01 >> sh8) & 255) * w01 + ((p11 >> sh8) & 255) * w11;
            res |= (uint)Math.Min(255, (int)(c + 0.5f)) << sh8;
        }
        return (int)res;
    }
    uint Px(int x, int y) { return (x < 0 || y < 0 || x >= sw || y >= sh) ? 0 : (uint)src[y * sw + x]; }

    public float DripRadius() { return 4.2f * scale * cfg.DripSize; }
}
