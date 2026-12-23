using System;
using System.Collections.Generic;
using BepInEx.Logging;
using GPUTools.Physics.Scripts.Kernels;
using GPUTools.Common.Scripts.PL.Tools;
using GPUTools.Physics.Scripts.Behaviours;
using GPUTools.Physics.Scripts.Types.Shapes;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost, part "GpuColliderFeed" (GPUCollidersManager.FixedUpdate = 0.97 ms per frame, ~1.2 ms per physics step with 6
    /// Persons = half of all FixedUpdate time). Every physics step VaM hands the world position and radius of every sphere / capsule
    /// collider of every Person to the GPU (hair and cloth simulation collide with them); per collider its getters ask Unity for the
    /// collider's Transform 2-4 times and for lossyScale twice. Here the same values come from the SAME Unity calls on the same
    /// arguments (TransformPoint of the collider's own Transform, lossyScale.x, the collider's center / radius), with the Transform
    /// remembered per collider and lossyScale read once: bit-identical buffers, fewer native calls. Only the steady case is taken over
    /// (buffers already the size of the collider lists); every other case is VaM's own method. [Debug] Verify compares every value
    /// with VaM's own getters (test only, slower).
    /// </summary>
    internal sealed class GpuColliderFeed
    {
        private static ManualLogSource _log;
        public static bool On, Verify;
        public static long Taken, Fallback, Mismatches;

        private static AccessTools.FieldRef<GPUCollidersManager, List<GPUCollidersConsumer>> _consumers;
        private static AccessTools.FieldRef<GPUCollidersManager, List<GpuSphereCollider>> _spheresList;
        private static AccessTools.FieldRef<GPUCollidersManager, List<CapsuleLineSphereCollider>> _linesList;
        private static AccessTools.FieldRef<GPUCollidersManager, List<PlaneCollider>> _planesList;
        private static AccessTools.FieldRef<GPUCollidersManager, GpuBuffer<GPSphere>> _spheres, _oldSpheres;
        private static AccessTools.FieldRef<GPUCollidersManager, GpuBuffer<GPLineSphere>> _lines, _oldLines;
        private static AccessTools.FieldRef<GPUCollidersManager, GpuBuffer<Vector4>> _planes;
        private static AccessTools.FieldRef<GPUCollidersManager, ParticleSphereCopyKernel> _sphereCopy;
        private static AccessTools.FieldRef<GPUCollidersManager, ParticleSphereProcessKernel> _sphereProcess;
        private static AccessTools.FieldRef<GPUCollidersManager, ParticleLineSphereCopyKernel> _lineCopy;
        private static AccessTools.FieldRef<GPUCollidersManager, ParticleLineSphereProcessKernel> _lineProcess;

        // the Transform of each collider, by its place in VaM's list (checked by reference every step)
        private static GpuSphereCollider[] _sKey = new GpuSphereCollider[0]; private static Transform[] _sT = new Transform[0];
        private static CapsuleLineSphereCollider[] _lKey = new CapsuleLineSphereCollider[0]; private static Transform[] _lT = new Transform[0];

        public GpuColliderFeed(ManualLogSource log) { _log = log; }

        public void Apply(Harmony h)
        {
            // the prefix replaces VaM's whole method; a replaced Assembly-CSharp (MisIV) may have changed it, so stand down
            if (!VamPerf.PackageIndex.Compat.IsVanilla) { _log.LogInfo("CpuBoost GpuColliderFeed stands down: Assembly-CSharp is not vanilla (MisIV?), VaM's own collider feed runs"); return; }
            var m = AccessTools.Method(typeof(GPUCollidersManager), "ComputeColliders");
            if (m == null || m.GetParameters().Length != 0) throw new Exception("GPUCollidersManager.ComputeColliders not as expected");
            _consumers = AccessTools.FieldRefAccess<GPUCollidersManager, List<GPUCollidersConsumer>>("consumers");
            _spheresList = AccessTools.FieldRefAccess<GPUCollidersManager, List<GpuSphereCollider>>("sphereColliders");
            _linesList = AccessTools.FieldRefAccess<GPUCollidersManager, List<CapsuleLineSphereCollider>>("lineSphereColliders");
            _planesList = AccessTools.FieldRefAccess<GPUCollidersManager, List<PlaneCollider>>("planeColliders");
            _spheres = AccessTools.FieldRefAccess<GPUCollidersManager, GpuBuffer<GPSphere>>("spheres");
            _oldSpheres = AccessTools.FieldRefAccess<GPUCollidersManager, GpuBuffer<GPSphere>>("oldSpheres");
            _lines = AccessTools.FieldRefAccess<GPUCollidersManager, GpuBuffer<GPLineSphere>>("lineSpheres");
            _oldLines = AccessTools.FieldRefAccess<GPUCollidersManager, GpuBuffer<GPLineSphere>>("oldLineSpheres");
            _planes = AccessTools.FieldRefAccess<GPUCollidersManager, GpuBuffer<Vector4>>("planes");
            _sphereCopy = AccessTools.FieldRefAccess<GPUCollidersManager, ParticleSphereCopyKernel>("sphereCopyKernel");
            _sphereProcess = AccessTools.FieldRefAccess<GPUCollidersManager, ParticleSphereProcessKernel>("sphereProcessKernel");
            _lineCopy = AccessTools.FieldRefAccess<GPUCollidersManager, ParticleLineSphereCopyKernel>("lineSphereCopyKernel");
            _lineProcess = AccessTools.FieldRefAccess<GPUCollidersManager, ParticleLineSphereProcessKernel>("lineSphereProcessKernel");
            h.Patch(m, prefix: new HarmonyMethod(typeof(GpuColliderFeed), nameof(Prefix)));
            On = true;
        }

        public void Stop() { On = false; }

        private static float _nextLog;
        public void Tick(float now)
        {
            if (now < _nextLog) return;
            _nextLog = now + 30f;
            if (Taken + Fallback > 0) _log.LogInfo("CpuBoost GpuColliderFeed: " + Taken + " physics steps fed by us, " + Fallback + " by VaM" + (Verify ? ", " + Mismatches + " value(s) different from VaM's" : "") + " (last 30 s)");
            Taken = Fallback = Mismatches = 0;
        }

        // false = done here; true = VaM's own method runs (anything but the steady case)
        private static bool Prefix(GPUCollidersManager __instance)
        {
            if (!On) return true;
            try
            {
                var g = __instance;
                if (_consumers(g).Count <= 0) return false; // VaM returns at once too
                var sl = _spheresList(g); var ll = _linesList(g); var pl = _planesList(g);
                GpuBuffer<GPSphere> sp = _spheres(g), osp = _oldSpheres(g);
                GpuBuffer<GPLineSphere> ln = _lines(g), oln = _oldLines(g);
                var pb = _planes(g);
                // steady = every buffer exists with its list's size (VaM's method re-creates them otherwise; empty lists: VaM's path)
                if (sl.Count == 0 || ll.Count == 0 || sp == null || osp == null || sp.Count != sl.Count || osp.Count != sl.Count ||
                    ln == null || oln == null || ln.Count != ll.Count || oln.Count != ll.Count ||
                    (pl.Count > 0 ? pb == null || pb.Count != pl.Count : pb != null)) { Fallback++; return true; }

                _sphereCopy(g).Dispatch(); // VaM: copy before filling when the buffers were not new
                Fit(ref _sKey, ref _sT, sl.Count);
                var d = sp.Data;
                for (int i = 0; i < sl.Count; i++)
                {
                    var c = sl[i];
                    if (!ReferenceEquals(_sKey[i], c)) { _sKey[i] = c; _sT[i] = c.transform; }
                    var t = _sT[i];
                    var col = c.sphereCollider;
                    bool has = col != null;
                    d[i].Position = t.TransformPoint(has ? col.center : Vector3.zero);
                    d[i].Radius = (has ? col.radius + c.oversizeRadius : 0f) * t.lossyScale.x;
                    d[i].Friction = c.friction;
                    if (Verify) Check(d[i].Position, c.worldCenter, d[i].Radius, c.worldRadius);
                }
                sp.PushData();
                _sphereProcess(g).Dispatch();

                _lineCopy(g).Dispatch();
                Fit(ref _lKey, ref _lT, ll.Count);
                var e = ln.Data;
                for (int i = 0; i < ll.Count; i++)
                {
                    var c = ll[i];
                    if (!ReferenceEquals(_lKey[i], c)) { _lKey[i] = c; _lT[i] = c.transform; }
                    var t = _lT[i];
                    float s = t.lossyScale.x;
                    e[i].PositionA = t.TransformPoint(c.A);
                    e[i].PositionB = t.TransformPoint(c.B);
                    e[i].RadiusA = c.RadiusA * s;
                    e[i].RadiusB = c.RadiusB * s;
                    e[i].Friction = c.friction;
                    if (Verify) { Check(e[i].PositionA, c.WorldA, e[i].RadiusA, c.WorldRadiusA); Check(e[i].PositionB, c.WorldB, e[i].RadiusB, c.WorldRadiusB); }
                }
                ln.PushData();
                _lineProcess(g).Dispatch();

                if (pb != null)
                {
                    var p = pb.Data;
                    for (int k = 0; k < pl.Count; k++) p[k] = pl[k].GetWorldData();
                    pb.PushData();
                }
                Taken++;
                return false;
            }
            catch (Exception ex)
            {
                On = false;
                _log.LogError("CpuBoost GpuColliderFeed stopped for this session (VaM's own method from now on): " + ex.Message);
                return true;
            }
        }

        private static void Fit<TK>(ref TK[] keys, ref Transform[] ts, int n)
        {
            if (keys.Length >= n) return;
            Array.Resize(ref keys, n); Array.Resize(ref ts, n);
        }

        private static void Check(Vector3 ours, Vector3 vams, float r, float vr)
        {
            if (ours.x != vams.x || ours.y != vams.y || ours.z != vams.z || r != vr) Mismatches++;
        }
    }
}
