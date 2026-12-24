using UnityEngine;

namespace VamPerf.PersonLOD
{
    /// <summary>How far something is from whoever looks at it: the viewer or, when nearer, any other enabled camera that draws its
    /// layer (a WindowCamera filming a Person; UI cameras draw other layers). Cameras are read once per frame, nothing is allocated.</summary>
    internal static class Watched
    {
        private static int _frame = -1, _n;
        private static Camera[] _cams = new Camera[16];

        public static bool Distance(Bounds box, int layer, out float distance)
        {
            distance = 0f;
            Vector3 viewer;
            if (!Viewer.Position(out viewer)) return false;
            float sqr = box.SqrDistance(viewer);
            if (_frame != Time.frameCount)
            {
                _frame = Time.frameCount;
                int count = Camera.allCamerasCount;
                if (_cams.Length < count) _cams = new Camera[count * 2];
                _n = Camera.GetAllCameras(_cams);
            }
            for (int i = 0; i < _n; i++)
            {
                var c = _cams[i];
                if (c != null && (c.cullingMask & (1 << layer)) != 0) sqr = Mathf.Min(sqr, box.SqrDistance(c.transform.position));
            }
            distance = Mathf.Sqrt(sqr);
            return true;
        }
    }
}
