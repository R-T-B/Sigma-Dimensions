using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SigmaDimensionsPlugin
{
    /// <summary>
    /// Fits the buildings of a surface site to rescaled terrain.
    /// A site is one rigid object placed by its center, and the height of every building in it was authored for the
    /// slopes of the unscaled planet. Resize and landscape change those slopes, so away from the center the buildings
    /// end up above or below the ground, and a site on a coast ends up away from the shore.
    ///
    /// The unscaled ground is still there to be read: a point that was x meters from the center is now
    /// Resize * x meters from it, at Resize * landscape times its altitude. Comparing that with the ground that is
    /// actually under a building gives the building's correction for any combination of settings.
    /// </summary>
    internal class TerrainFixer
    {
        // Steps between the center and the edge of a site when looking for the shore, and directions to look in
        const int shoreSteps = 60;
        const int shoreDirections = 72;

        // Points along each side of a building where the ground is compared
        const int groundSamples = 7;

        // Buildings that are closer than this belong together and move as one (meters)
        const float buildingGap = 1;

        // The overload that counts terrain-shaping mods near quads that have not been built yet
        static readonly Func<PQS, Vector3d, bool, double> surfaceHeight = GetSurfaceHeightMethod();
        static readonly MethodInfo resetCity2 = typeof(PQSCity2).GetMethod("Reset", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        readonly CelestialBody body;
        readonly PQS pqs;
        readonly double resize;
        readonly double landscape;
        readonly double resizeBuildings;

        internal TerrainFixer(CelestialBody body, double resize, double landscape, double resizeBuildings)
        {
            this.body = body;
            pqs = body.pqsController;
            this.resize = resize;
            this.landscape = landscape;
            this.resizeBuildings = resizeBuildings;
        }

        internal static bool IsNeeded(CelestialBody body, double resize, double landscape, double resizeBuildings)
        {
            return body.pqsController != null && resizeBuildings > 0 && resize > 0 && landscape > 0 && (resize != 1 || landscape != 1);
        }

        /// <summary>
        /// Position and rotation of a site relative to the center of its planet.
        /// </summary>
        internal struct Pose
        {
            internal Vector3d up;
            internal QuaternionD rotation;

            // The direction from the center of the planet to a point at some meters from the center of the site
            internal Vector3d Direction(double x, double z, double radius)
            {
                return (up * radius + rotation * new Vector3d(x, 0, z)).normalized;
            }
        }

        // The game adds the launch sites of the expansion after Kopernicus has loaded, so PQSModsFixer never sees the
        // terrain that they flatten.
        internal void FixLaunchSiteAreas()
        {
            LaunchSite[] sites = PSystemSetup.Instance?.StockLaunchSites;

            for (int i = 0; i < sites?.Length; i++)
            {
                PQSSurfaceObject city = sites[i].pqsCity2 != null ? (PQSSurfaceObject)sites[i].pqsCity2 : sites[i].pqsCity;

                if (city == null || city.sphere != pqs)
                {
                    continue;
                }

                PQSMod_FlattenArea area = city.GetComponent<PQSMod_FlattenArea>();

                if (area != null)
                {
                    area.innerRadius *= resize;
                    area.outerRadius *= resize;
                    area.OnSetup();
                    Debug.Log("TerrainFixer.FixLaunchSiteAreas", "    > Resized the flat area of " + city.name + " to " + area.outerRadius);
                }
            }
        }

        internal static Pose GetPose(PQSCity city)
        {
            Vector3 up = city.repositionRadial.normalized;
            Quaternion rotation = city.reorientToSphere ? Quaternion.FromToRotation(city.reorientInitialUp, up) * Quaternion.AngleAxis(city.reorientFinalAngle, Vector3.up) : city.transform.localRotation;
            return new Pose { up = ((Vector3d)city.repositionRadial).normalized, rotation = rotation };
        }

        internal static Pose GetPose(PQSCity2 city)
        {
            double lat = city.lat * Math.PI / 180;
            double lon = city.lon * Math.PI / 180;
            Vector3d up = new Vector3d(Math.Cos(lat) * Math.Cos(lon), Math.Sin(lat), Math.Cos(lat) * Math.Sin(lon));
            Quaternion rotation = city.baseRotFacesNorthPole ? city.transform.localRotation : Quaternion.FromToRotation(city.up, up) * Quaternion.AngleAxis((float)city.rotation, Vector3.up);
            return new Pose { up = up, rotation = rotation };
        }

        /// <summary>
        /// Moves the sites that stand on a coast, so that they are as far from the shore as on the unscaled planet.
        /// Everything that shares a center moves together.
        /// </summary>
        /// <param name="isGrouped">Whether a site belongs to a group, which has settings for its position</param>
        internal void FixCoastalSites(PQSCity2[] cities, Predicate<PQSCity2> isGrouped)
        {
            if (!body.ocean)
            {
                return;
            }

            List<List<PQSCity2>> sites = new List<List<PQSCity2>>();

            for (int i = 0; i < cities.Length; i++)
            {
                if (isGrouped(cities[i]) || !IsOnSphere(cities[i]))
                {
                    continue;
                }

                Vector3d up = GetPose(cities[i]).up;
                List<PQSCity2> site = sites.Find(s => (GetPose(s[0]).up - up).magnitude * pqs.radius < 1);

                if (site == null)
                {
                    sites.Add(site = new List<PQSCity2>());
                }

                site.Add(cities[i]);
            }

            for (int i = 0; i < sites.Count; i++)
            {
                // Sites that shape the terrain bring their own ground with them
                if (sites[i].TrueForAll(c => c.snapToSurface && !c.setOnWaterSurface && c.GetComponents<PQSMod>().Length == 1))
                {
                    FixCoastalSite(sites[i]);
                }
            }
        }

        void FixCoastalSite(List<PQSCity2> site)
        {
            float reach = 0;

            for (int i = 0; i < site.Count; i++)
            {
                Footprint footprint = Footprint.Of(site[i].transform, Matrix4x4.identity);
                reach = Mathf.Max(reach, footprint.Reach);
            }

            Pose pose = GetPose(site[0]);

            if (reach <= 0 || !FindShore(pose, reach * resize, out Vector3d direction, out double distance))
            {
                return;
            }

            // The distance was distance / resize, in a site that has been resized by resizeBuildings since
            double slide = distance * (1 - resizeBuildings / resize);
            Vector3d up = (pose.up * pqs.radius + direction * slide).normalized;

            for (int i = 0; i < site.Count; i++)
            {
                SetCoordinates(site[i], up);
                UnityEngine.Debug.Log("[SigmaLog SD]: Moved " + site[i].name + " by " + slide.ToString("F1") + " m, to " + (distance - slide).ToString("F1") + " m from the shore");
            }
        }

        bool FindShore(Pose pose, double reach, out Vector3d direction, out double distance)
        {
            bool dry = Altitude(pose.up) >= 0;
            direction = Vector3d.zero;
            distance = double.MaxValue;

            for (int i = 0; i < shoreDirections; i++)
            {
                double angle = 2 * Math.PI * i / shoreDirections;
                double x = Math.Sin(angle);
                double z = Math.Cos(angle);

                for (int j = 1; j <= shoreSteps && reach * (j - 1) / shoreSteps < distance; j++)
                {
                    double far = reach * j / shoreSteps;

                    if (Altitude(pose.Direction(x * far, z * far, pqs.radius)) >= 0 == dry)
                    {
                        continue;
                    }

                    double near = reach * (j - 1) / shoreSteps;

                    for (int k = 0; k < 12; k++)
                    {
                        double middle = (near + far) / 2;

                        if (Altitude(pose.Direction(x * middle, z * middle, pqs.radius)) >= 0 == dry)
                        {
                            near = middle;
                        }
                        else
                        {
                            far = middle;
                        }
                    }

                    if (far < distance)
                    {
                        distance = far;
                        direction = pose.rotation * new Vector3d(x, 0, z);
                    }

                    break;
                }
            }

            return distance < double.MaxValue;
        }

        /// <summary>
        /// Raises or lowers each building of a site by itself, so that it stands as deep in the ground as on the
        /// unscaled planet. Sites with a single building are placed by their center and need no correction.
        /// </summary>
        /// <param name="city">The site, in its final position</param>
        /// <param name="unscaled">The pose that the site was authored for</param>
        internal void FixBuildings(PQSSurfaceObject city, Pose unscaled)
        {
            // A site at a fixed altitude doesn't follow the ground, not even at its center
            if (!IsOnSphere(city) || !FollowsGround(city))
            {
                return;
            }

            List<Building> buildings = GetBuildings(city.transform, out Matrix4x4 toCity);

            if (buildings.FindAll(b => b.footprint.HasSize).Count < 2)
            {
                return;
            }

            // A decal is part of the unscaled ground only as long as it has been resized with the planet
            List<double[]> unscaledGround = buildings.ConvertAll(b => GetGround(b.footprint, unscaled, resize, resize * landscape));

            Pose current = new Pose { up = ((Vector3d)city.transform.localPosition).normalized, rotation = city.transform.localRotation };
            FitDecal(city, current);

            Vector3 up = toCity.inverse.MultiplyVector(Vector3.up);

            for (int i = 0; i < buildings.Count; i++)
            {
                double[] corrections = GetGround(buildings[i].footprint, current, resizeBuildings, resizeBuildings);

                for (int j = 0; j < corrections.Length; j++)
                {
                    corrections[j] -= unscaledGround[i][j];
                }

                // The middle one, because the ground around a level area says nothing about the building that stands on it
                Array.Sort(corrections);
                double correction = corrections[corrections.Length / 2];

                for (int j = 0; j < buildings[i].parts.Count; j++)
                {
                    buildings[i].parts[j].localPosition += up * (float)correction;
                }

                Debug.Log("TerrainFixer.FixBuildings", "    > " + city.name + "/" + buildings[i].parts[0].name + " moved by " + correction);
            }
        }

        /// <summary>
        /// Gives the decal that levels the ground of a site the size of the buildings. PQSModsFixer resizes it with the
        /// planet, which moves its level areas away from the buildings that stand on them.
        /// </summary>
        void FitDecal(PQSSurfaceObject city, Pose current)
        {
            PQSMod_MapDecal decal = city.GetComponent<PQSMod_MapDecal>();

            // Groups can move a site away from its decal
            if (decal == null || (((Vector3d)decal.position).normalized - current.up).magnitude * pqs.radius > decal.radius * 0.1)
            {
                return;
            }

            double height = resizeBuildings / (resize * landscape);
            double center = Altitude(current.up) / (resize * landscape);

            // The height at the center stays, and the differences from it get the scale of the buildings
            if (decal.absolute)
            {
                decal.absoluteOffset += (float)((center - decal.absoluteOffset) * (1 - height));
            }

            decal.heightMapDeformity *= height;
            decal.radius *= resizeBuildings / resize;
            decal.OnSetup();
            UnityEngine.Debug.Log("[SigmaLog SD]: Resized the terrain decal of " + city.name + " to " + decal.radius.ToString("F0") + " m");
        }

        // The height of the ground at points all over the footprint of a building, relative to the ground at the center,
        // which is what the site is placed on. The scales convert from the units of the site to the terrain of the planet.
        double[] GetGround(Footprint footprint, Pose pose, double horizontalScale, double verticalScale)
        {
            double center = Altitude(pose.up);
            double[] ground = new double[groundSamples * groundSamples];

            for (int i = 0; i < ground.Length; i++)
            {
                double x = Mathf.Lerp(footprint.min.x, footprint.max.x, i / groundSamples / (groundSamples - 1f));
                double z = Mathf.Lerp(footprint.min.y, footprint.max.y, i % groundSamples / (groundSamples - 1f));

                ground[i] = (Altitude(pose.Direction(x * horizontalScale, z * horizontalScale, pqs.radius)) - center) / verticalScale;

                // A site is flat, so the ground also drops away from it with the curvature of the planet
                ground[i] -= (x * x + z * z) * horizontalScale / (2 * pqs.radius);
            }

            return ground;
        }

        /// <summary>
        /// Lets a site that the game has already placed be placed again, on the terrain as it is after the fixes.
        /// </summary>
        internal void Reset(PQSCity2 city)
        {
            if (!city.PositioningCompleted || !city.snapToSurface || !IsOnSphere(city))
            {
                return;
            }

            // Sites that are placed while the planets are still being set up lose their coordinates
            SetCoordinates(city, ((Vector3d)city.transform.localPosition).normalized);
            resetCity2?.Invoke(city, null);
        }

        static void SetCoordinates(PQSCity2 city, Vector3d up)
        {
            city.lat = Math.Asin(up.y) * 180 / Math.PI;
            city.lon = Math.Atan2(up.z, up.x) * 180 / Math.PI;
        }

        // The position of a site is relative to its parent, so only a direct child of the sphere is where it says it is
        bool IsOnSphere(PQSSurfaceObject city)
        {
            return city.transform.parent == pqs.transform;
        }

        static bool FollowsGround(PQSSurfaceObject city)
        {
            return city is PQSCity ? ((PQSCity)city).repositionToSphereSurface : ((PQSCity2)city).snapToSurface;
        }

        double Altitude(Vector3d direction)
        {
            return surfaceHeight(pqs, direction, true) - pqs.radius;
        }

        static Func<PQS, Vector3d, bool, double> GetSurfaceHeightMethod()
        {
            MethodInfo method = typeof(PQS).GetMethod("GetSurfaceHeight", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Vector3d), typeof(bool) }, null);

            if (method == null)
            {
                return (pqs, direction, overrideQuadBuildCheck) => pqs.GetSurfaceHeight(direction);
            }

            return (Func<PQS, Vector3d, bool, double>)Delegate.CreateDelegate(typeof(Func<PQS, Vector3d, bool, double>), method);
        }

        class Building
        {
            internal Footprint footprint;
            internal List<Transform> parts = new List<Transform>();
        }

        /// <summary>
        /// The rectangle that an object covers, seen from above, in the coordinates of its site.
        /// </summary>
        struct Footprint
        {
            internal Vector2 min;
            internal Vector2 max;

            internal bool HasSize => max.x > min.x || max.y > min.y;

            // Distance of the farthest corner from the center of the site
            internal float Reach => HasSize ? new Vector2(Mathf.Max(Mathf.Abs(min.x), Mathf.Abs(max.x)), Mathf.Max(Mathf.Abs(min.y), Mathf.Abs(max.y))).magnitude : 0;

            internal static Footprint Of(Transform root, Matrix4x4 rootToCity)
            {
                Footprint footprint = new Footprint { min = Vector2.one * float.MaxValue, max = Vector2.one * float.MinValue };
                footprint.Add(root, rootToCity);
                return footprint;
            }

            // Goes through the local transforms, because world positions are only precise to decimeters on a planet
            void Add(Transform transform, Matrix4x4 toCity)
            {
                Mesh mesh = transform.GetComponent<MeshFilter>()?.sharedMesh;

                if (mesh != null)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 corner = mesh.bounds.center + Vector3.Scale(mesh.bounds.extents, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1));
                        Vector3 point = toCity.MultiplyPoint3x4(corner);
                        min = Vector2.Min(min, new Vector2(point.x, point.z));
                        max = Vector2.Max(max, new Vector2(point.x, point.z));
                    }
                }

                for (int i = 0; i < transform.childCount; i++)
                {
                    Transform child = transform.GetChild(i);

                    // A site inside of another site has its own position
                    if (child.GetComponent<PQSSurfaceObject>() == null)
                    {
                        Add(child, toCity * LocalMatrix(child));
                    }
                }
            }

            internal bool Touches(Footprint other)
            {
                return min.x - buildingGap < other.max.x && other.min.x - buildingGap < max.x && min.y - buildingGap < other.max.y && other.min.y - buildingGap < max.y;
            }

            internal void Add(Footprint other)
            {
                min = Vector2.Min(min, other.min);
                max = Vector2.Max(max, other.max);
            }
        }

        static Matrix4x4 LocalMatrix(Transform transform)
        {
            return Matrix4x4.TRS(transform.localPosition, transform.localRotation, transform.localScale);
        }

        // The separate buildings of a site. toCity converts from the parent of the buildings to the site.
        static List<Building> GetBuildings(Transform city, out Matrix4x4 toCity)
        {
            // Go down through the objects that only hold the buildings together
            Transform parent = city;
            toCity = Matrix4x4.identity;

            while (parent.childCount == 1 && parent.GetChild(0).GetComponent<MeshFilter>() == null)
            {
                parent = parent.GetChild(0);
                toCity *= LocalMatrix(parent);
            }

            List<Building> buildings = new List<Building>();

            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);

                // A site inside of another site places itself
                if (child.GetComponent<PQSSurfaceObject>() != null)
                {
                    continue;
                }

                Footprint footprint = Footprint.Of(child, toCity * LocalMatrix(child));

                if (!footprint.HasSize)
                {
                    Vector3 point = toCity.MultiplyPoint3x4(child.localPosition);
                    footprint.min = footprint.max = new Vector2(point.x, point.z);
                }

                Building building = new Building { footprint = footprint };
                building.parts.Add(child);

                // Merge the buildings that this one connects, until it touches none of the others
                int touching;

                while ((touching = buildings.FindIndex(b => b.footprint.Touches(building.footprint))) != -1)
                {
                    building.footprint.Add(buildings[touching].footprint);
                    building.parts.AddRange(buildings[touching].parts);
                    buildings.RemoveAt(touching);
                }

                buildings.Add(building);
            }

            return buildings;
        }
    }
}
