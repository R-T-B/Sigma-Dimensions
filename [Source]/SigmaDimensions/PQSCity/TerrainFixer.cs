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

        // Whatever is closer than this to a launch site on the unscaled planet is a part of it (meters)
        const double launchSiteRadius = 500;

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
        /// Whether a site only holds other sites that place themselves, such as the buildings of Glacier Lake. The game
        /// leaves it at the center of the planet, where the positions of the sites in it are relative to the planet.
        /// </summary>
        internal static bool IsHolder(PQSCity2 city)
        {
            return !city.PositioningCompleted && !city.OrientateOnStart && !city.OrientateOnPostSetup && city.GetComponentsInChildren<PQSCity2>(true).Length > 1;
        }

        /// <summary>
        /// Moves the parts of a launch site that have their own coordinates back to their distance from it on the
        /// unscaled planet, and moves sites that have the shore running through them back to their distance from it.
        /// </summary>
        /// <param name="isGrouped">Whether a site belongs to a group, which has settings for its position</param>
        internal void FixPositions(PQSCity2[] cities, Predicate<PQSCity2> isGrouped)
        {
            // The first one of each site is its center
            List<List<PQSCity2>> sites = new List<List<PQSCity2>>();
            PQSCity2[] free = Array.FindAll(cities, c => !isGrouped(c) && IsOnSphere(c));

            foreach (PQSCity2 city in Array.FindAll(free, IsLaunchSite))
            {
                sites.Add(new List<PQSCity2> { city });
            }

            foreach (PQSCity2 city in Array.FindAll(free, c => !IsLaunchSite(c)))
            {
                List<PQSCity2> site = sites.Find(s => IsLaunchSite(s[0]) && UnscaledDistance(s[0], city) < launchSiteRadius);

                if (site == null)
                {
                    sites.Add(site = new List<PQSCity2>());
                }

                site.Add(city);
            }

            for (int i = 0; i < sites.Count; i++)
            {
                FixPosition(sites[i]);
            }
        }

        void FixPosition(List<PQSCity2> site)
        {
            Pose center = GetPose(site[0]);
            Vector3d up = center.up;

            // Sites that shape the terrain bring their own ground with them, and with it their own shore
            if (body.ocean && site.TrueForAll(c => c.snapToSurface && !c.setOnWaterSurface && c.GetComponents<PQSMod>().Length == 1))
            {
                if (FindShore(center, GetFootprint(site), out Vector3d direction, out double distance))
                {
                    // It was distance / resize, in a site that has been resized by resizeBuildings since
                    double slide = distance * (1 - resizeBuildings / resize);
                    up = (up * pqs.radius + direction * slide).normalized;
                    UnityEngine.Debug.Log("[SigmaLog SD]: Moved " + site[0].name + " by " + slide.ToString("F1") + " m, to " + (distance - slide).ToString("F1") + " m from the shore");
                }
            }

            for (int i = 0; i < site.Count; i++)
            {
                Vector3d old = GetPose(site[i]).up;
                Vector3d moved = (up + (old - center.up) * (resizeBuildings / resize)).normalized;

                if ((moved - old).magnitude * pqs.radius > 0.01)
                {
                    SetCoordinates(site[i], moved);
                }
            }
        }

        // The area that all parts of a site cover on the unscaled planet, in the coordinates of the first one
        Footprint GetFootprint(List<PQSCity2> site)
        {
            Pose center = GetPose(site[0]);
            QuaternionD toCenter = QuaternionD.Inverse(center.rotation);
            Footprint footprint = Footprint.Empty;
            footprint.Add(Vector2.zero);

            for (int i = 0; i < site.Count; i++)
            {
                Pose pose = GetPose(site[i]);
                Vector3d offset = (pose.up - center.up) * pqs.radius / resize;
                Footprint part = Footprint.Of(site[i].transform, Matrix4x4.identity);

                for (int j = 0; part.HasSize && j < 4; j++)
                {
                    Vector3d corner = new Vector3d((j & 1) == 0 ? part.min.x : part.max.x, 0, (j & 2) == 0 ? part.min.y : part.max.y);
                    Vector3d point = toCenter * (offset + pose.rotation * corner);
                    footprint.Add(new Vector2((float)point.x, (float)point.z));
                }
            }

            return footprint;
        }

        double UnscaledDistance(PQSCity2 a, PQSCity2 b)
        {
            return (GetPose(a).up - GetPose(b).up).magnitude * pqs.radius / resize;
        }

        static bool IsLaunchSite(PQSCity2 city)
        {
            return city.launchSite != null && city.launchSite.pqsCity2 == city;
        }

        // The nearest shore to the center of a site, as far as its footprint goes
        bool FindShore(Pose pose, Footprint footprint, out Vector3d direction, out double distance)
        {
            bool dry = Altitude(pose.up) >= 0;
            direction = Vector3d.zero;
            distance = double.MaxValue;

            for (int i = 0; i < shoreDirections; i++)
            {
                double angle = 2 * Math.PI * i / shoreDirections;
                double x = Math.Sin(angle);
                double z = Math.Cos(angle);
                double reach = footprint.DistanceToEdge(x, z) * resize;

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
        /// unscaled planet. A single building that stands on the center of its site needs no correction.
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

            List<Building> solid = buildings.FindAll(b => b.footprint.HasSize);

            if (solid.Count == 0 || (solid.Count == 1 && solid[0].footprint.HasCenter))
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

        // The game sets the position of a site relative to its parent, which is right only if nothing between the site
        // and the sphere has a position of its own
        bool IsOnSphere(PQSSurfaceObject city)
        {
            Transform parent = city.transform.parent;

            while (parent != null && parent != pqs.transform && parent.localPosition == Vector3.zero && parent.localRotation == Quaternion.identity && parent.localScale == Vector3.one)
            {
                parent = parent.parent;
            }

            return parent == pqs.transform;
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

            internal bool HasCenter => min.x <= 0 && max.x >= 0 && min.y <= 0 && max.y >= 0;

            internal static Footprint Empty => new Footprint { min = Vector2.one * float.MaxValue, max = Vector2.one * float.MinValue };

            // From the center of the site, which has to be in the footprint
            internal double DistanceToEdge(double x, double z)
            {
                double alongX = x > 0 ? max.x / x : x < 0 ? min.x / x : double.MaxValue;
                double alongZ = z > 0 ? max.y / z : z < 0 ? min.y / z : double.MaxValue;
                return Math.Min(alongX, alongZ);
            }

            internal static Footprint Of(Transform root, Matrix4x4 rootToCity)
            {
                Footprint footprint = Empty;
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
                        Add(new Vector2(point.x, point.z));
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

            internal void Add(Vector2 point)
            {
                min = Vector2.Min(min, point);
                max = Vector2.Max(max, point);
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
