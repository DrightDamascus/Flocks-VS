using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace Flocks
{
    /// <summary>
    /// Bakes a bird shape's flap / soar poses into static meshes so no animator or entity is needed: a full flap cycle,
    /// a full soar cycle, and blend poses from flap frame 0 to soar frame 0 so birds ease between flapping and gliding.
    /// Keyframes are joined with a cyclic Catmull-Rom spline instead of straight lines, so wings do not snap at the
    /// top and bottom of a stroke (vanilla bird shapes may have as few as three keyframes).
    /// </summary>
    public class BirdMeshes : ITexPositionSource
    {
        public const int FlapFrames = 48, SoarFrames = 32, BlendFrames = 12;

        private readonly ICoreClientAPI capi;
        private readonly Dictionary<string, AssetLocation> textures = new();
        public MultiTextureMeshRef[] Flap, Soar, Blend;
        public bool Ok => Flap != null && Soar != null && Blend != null;

        /// <summary>A shape to try; texOverride replaces a texture path the shape gets wrong.</summary>
        public record Candidate(string Name, AssetLocation Shape, string Flap, string Soar, string TexOverride = null);

        private readonly string species;
        private readonly Candidate[] candidates;

        public BirdMeshes(ICoreClientAPI capi, string species, params Candidate[] candidates)
        {
            this.capi = capi; this.species = species; this.candidates = candidates;
        }

        // ITexPositionSource, for the tesselator: where each of the shape's textures sits in the entity atlas, added the
        // first time it is asked for. A code the shape doesn't define gets its first texture; with none, the game's
        // "unknown" texture.
        public Size2i AtlasSize => capi.EntityTextureAtlas.Size;

        public TextureAtlasPosition this[string code]
        {
            get
            {
                ITextureAtlasAPI atlas = capi.EntityTextureAtlas;
                AssetLocation tex = textures.TryGetValue(code, out var named) ? named : textures.Values.FirstOrDefault();
                if (tex == null) return atlas.UnknownTexturePosition;
                atlas.GetOrInsertTexture(tex, out _, out TextureAtlasPosition at);
                return at ?? atlas.UnknownTexturePosition;
            }
        }

        private Shape shape;
        private readonly Dictionary<string, ShapeElement> byName = new();
        private readonly Dictionary<string, Rot> baseRot = new();
        private readonly Dictionary<string, (double[] from, double[] to)> baseBox = new();
        /// <summary>Largest width of any baked pose (wingspan, or body length if larger), in blocks before BirdScale.</summary>
        public float Span { get; private set; }

        /// <summary>An element's rotation (degrees) and, from an animation, its offset (voxels, as the game's
        /// keyframes give them).</summary>
        private struct Rot
        {
            public double X, Y, Z, OX, OY, OZ;
            public Rot(double x, double y, double z, double ox = 0, double oy = 0, double oz = 0) { X = x; Y = y; Z = z; OX = ox; OY = oy; OZ = oz; }
        }

        public void Load()
        {
            if (Ok) return;
            foreach (var c in candidates)
            {
                try { if (TryLoad(c.Name, c.Shape, c.Flap, c.Soar, c.TexOverride)) return; }
                catch (Exception ex) { capi.Logger.Error("[Flocks] {0} mesh bake threw: {1}", c.Name, ex); Dispose(); Flap = null; Soar = null; Blend = null; }
            }
            capi.Logger.Error("[Flocks] no shape could be loaded for {0} (tried {1}); that species is disabled",
                species, string.Join(", ", Array.ConvertAll(candidates, c => c.Name)));
        }

        private bool TryLoad(string name, AssetLocation path, string flapCode, string soarCode, string texOverride)
        {
            Shape baseShape = Shape.TryGet(capi, path);
            if (baseShape?.Textures == null || baseShape.Textures.Count == 0)
            {
                capi.Logger.Warning(baseShape == null ? "[Flocks] {0}: shape not found at {1}" : "[Flocks] {0}: shape at {1} has no textures", name, path);
                return false;
            }
            textures.Clear();
            foreach (var (code, given) in baseShape.Textures)
            {
                // the atlas adds "textures/" and ".png" itself, so keep the bare path for it and only check the full one
                var loc = given.Clone();
                // a shape names its textures without a domain, which reads as "game": another mod's shape (Crow Bros)
                // means its own domain
                if (!capi.Assets.Exists(TexFile(loc)) && path.Domain != loc.Domain && capi.Assets.Exists(TexFile(new AssetLocation(path.Domain, loc.Path))))
                    loc = new AssetLocation(path.Domain, loc.Path);
                if (!capi.Assets.Exists(TexFile(loc)) && texOverride != null) loc = new AssetLocation("game", texOverride);
                if (!capi.Assets.Exists(TexFile(loc))) { capi.Logger.Warning("[Flocks] {0}: texture '{1}' missing at {2}", name, code, TexFile(loc)); return false; }
                textures[code] = loc;
            }
            // one shape object for every pose: each bake sets absolute rotations (base + animation), so nothing accumulates
            shape = baseShape;
            byName.Clear(); baseRot.Clear(); baseBox.Clear(); Span = 0;
            IndexElements(shape.Elements);
            foreach (var kv in byName)
            {
                baseRot[kv.Key] = new Rot(kv.Value.RotationX, kv.Value.RotationY, kv.Value.RotationZ);
                baseBox[kv.Key] = ((double[])kv.Value.From.Clone(), (double[])kv.Value.To.Clone());
            }
            Animation flap = AnimationByCode(baseShape, flapCode), soar = AnimationByCode(baseShape, soarCode);
            Flap = BakeCycle(flap, FlapFrames);
            Soar = BakeCycle(soar, SoarFrames);
            var from = Pose(flap, 0); var to = Pose(soar, 0);
            Blend = new MultiTextureMeshRef[BlendFrames];
            for (int i = 0; i < BlendFrames; i++) Blend[i] = Bake(Mix(from, to, i / (float)(BlendFrames - 1)));
            capi.Logger.Notification("[Flocks] baked {0} meshes from {1}: {2} flap, {3} soar, {4} blend frames, flap anim {5}, soar anim {6}, textures {7}",
                name, path, FlapFrames, SoarFrames, BlendFrames, flap != null, soar != null, string.Join(",", textures.Values));
            return true;
        }

        private static AssetLocation TexFile(AssetLocation loc) => loc.Clone().WithPathPrefixOnce("textures/").WithPathAppendixOnce(".png");

        /// <summary>The shape's animation with this code (the first, if it has several), or null.</summary>
        private static Animation AnimationByCode(Shape s, string code) => s.Animations == null ? null : Array.Find(s.Animations, a => a.Code == code);

        /// <summary>An animation's length in frames; 30 when it doesn't say (or there is none).</summary>
        private static int FrameCount(Animation anim) => anim != null && anim.QuantityFrames > 0 ? anim.QuantityFrames : 30;

        private MultiTextureMeshRef[] BakeCycle(Animation anim, int frames)
        {
            var meshes = new MultiTextureMeshRef[frames];
            int n = FrameCount(anim);
            for (int i = 0; i < frames; i++) meshes[i] = Bake(Pose(anim, i * n / (float)frames));
            return meshes;
        }

        /// <summary>Animation rotation and offset per element at a (fractional) frame; elements the animation never
        /// touches are left out.</summary>
        private Dictionary<string, Rot> Pose(Animation anim, float frame)
        {
            var pose = new Dictionary<string, Rot>();
            if (anim?.KeyFrames == null || anim.KeyFrames.Length == 0) return pose;
            foreach (string element in byName.Keys)
                if (Sample(anim, element, frame, out var r)) pose[element] = r;
            return pose;
        }

        private static Dictionary<string, Rot> Mix(Dictionary<string, Rot> a, Dictionary<string, Rot> b, float w)
        {
            var pose = new Dictionary<string, Rot>();
            var names = new HashSet<string>(a.Keys); names.UnionWith(b.Keys);
            foreach (var k in names)
            {
                a.TryGetValue(k, out var p); b.TryGetValue(k, out var q);
                pose[k] = new Rot(p.X + (q.X - p.X) * w, p.Y + (q.Y - p.Y) * w, p.Z + (q.Z - p.Z) * w,
                                  p.OX + (q.OX - p.OX) * w, p.OY + (q.OY - p.OY) * w, p.OZ + (q.OZ - p.OZ) * w);
            }
            return pose;
        }

        private MultiTextureMeshRef Bake(Dictionary<string, Rot> pose)
        {
            foreach (var kv in byName)
            {
                var r = baseRot[kv.Key]; var (from, to) = baseBox[kv.Key];
                pose.TryGetValue(kv.Key, out var d);
                kv.Value.RotationX = r.X + d.X; kv.Value.RotationY = r.Y + d.Y; kv.Value.RotationZ = r.Z + d.Z;
                // an offset moves the box (and its children) as the game's animator does, its rotation origin staying put
                kv.Value.From = new[] { from[0] + d.OX, from[1] + d.OY, from[2] + d.OZ };
                kv.Value.To = new[] { to[0] + d.OX, to[1] + d.OY, to[2] + d.OZ };
            }
            capi.Tesselator.TesselateShape("flocks-" + species, shape, out MeshData mesh, this);
            mesh.Translate(-0.5f, 0, -0.5f);
            Span = Math.Max(Span, Extent(mesh, 0)); Span = Math.Max(Span, Extent(mesh, 2));
            return capi.Render.UploadMultiTextureMesh(mesh);
        }

        /// <summary>Size of the mesh along one axis (0 = x, 2 = z), in blocks.</summary>
        private static float Extent(MeshData mesh, int axis)
        {
            float min = float.MaxValue, max = float.MinValue;
            for (int i = axis; i < mesh.XyzCount; i += 3) { min = Math.Min(min, mesh.xyz[i]); max = Math.Max(max, mesh.xyz[i]); }
            return max > min ? max - min : 0;
        }

        /// <summary>Every named element of the shape, children included, by name (a later one wins a clash of names).</summary>
        private void IndexElements(ShapeElement[] level)
        {
            foreach (ShapeElement el in level ?? Array.Empty<ShapeElement>())
            {
                if (el.Name != null) byName[el.Name] = el;
                IndexElements(el.Children);
            }
        }

        /// <summary>Cyclic Catmull-Rom through the keyframes that mention this element, so motion eases through each key.
        /// Rotation and offset each run through the keyframes that set them (Crow Bros' crow moves parts by offset).</summary>
        private static bool Sample(Animation anim, string name, float frame, out Rot r)
        {
            bool rot = Channel(anim, name, frame, e => e.RotationX, e => e.RotationY, e => e.RotationZ, out double x, out double y, out double z);
            bool off = Channel(anim, name, frame, e => e.OffsetX, e => e.OffsetY, e => e.OffsetZ, out double ox, out double oy, out double oz);
            r = new Rot(x, y, z, ox, oy, oz);
            return rot || off;
        }

        private static bool Channel(Animation anim, string name, float frame, System.Func<AnimationKeyFrameElement, double?> fx,
            System.Func<AnimationKeyFrameElement, double?> fy, System.Func<AnimationKeyFrameElement, double?> fz, out double x, out double y, out double z)
        {
            x = y = z = 0;
            // the keyframes that set this channel of this element, in frame order
            var byFrame = new List<(float f, AnimationKeyFrameElement e)>();
            foreach (var kf in anim.KeyFrames)
            {
                if (kf.Elements == null || !kf.Elements.TryGetValue(name, out var el) || el == null) continue;
                if (fx(el) == null && fy(el) == null && fz(el) == null) continue;
                byFrame.Add((kf.Frame, el));
            }
            if (byFrame.Count == 0) return false;
            byFrame.Sort((p, q) => p.f.CompareTo(q.f));
            int n = FrameCount(anim);
            int c = byFrame.Count;
            // segment i runs from byFrame[i] to byFrame[i+1] (wrapping); frames before the first key belong to the last segment
            int i = c - 1;
            for (int k = 0; k < c; k++) if (byFrame[k].f <= frame) i = k;
            var k0 = byFrame[(i - 1 + c) % c].e; var k1 = byFrame[i].e; var k2 = byFrame[(i + 1) % c].e; var k3 = byFrame[(i + 2) % c].e;
            float span = byFrame[(i + 1) % c].f - byFrame[i].f; if (span <= 0) span += n;
            float t = frame - byFrame[i].f; if (t < 0) t += n;
            float w = GameMath.Clamp(t / span, 0, 1);
            x = Spline(fx(k0), fx(k1), fx(k2), fx(k3), w);
            y = Spline(fy(k0), fy(k1), fy(k2), fy(k3), w);
            z = Spline(fz(k0), fz(k1), fz(k2), fz(k3), w);
            return true;
        }

        private static double Spline(double? a, double? b, double? c, double? d, float t)
        {
            double p0 = a ?? 0, p1 = b ?? 0, p2 = c ?? 0, p3 = d ?? 0;
            return 0.5 * (2 * p1 + (p2 - p0) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t * t + (3 * p1 - p0 - 3 * p2 + p3) * t * t * t);
        }

        public void Dispose()
        {
            foreach (var set in new[] { Flap, Soar, Blend }) if (set != null) foreach (var m in set) m?.Dispose();
        }
    }
}
