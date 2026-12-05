using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

[DisallowMultipleComponent]
public class RotatedPlaneTerrain : MonoBehaviour
{
    [Header("References")]
    public Transform target;
    public Camera terrainCamera;

    [Header("Chunk Settings")]
    [Min(8)] public int chunkResolution = 32;
    [Min(8)] public int chunkSize = 64;
    [Min(1)] public int renderDistance = 5;
    [Min(1)] public int unloadDistance = 7;

    [Header("Async Generation")]
    [Tooltip("Max chunk jobs running on background threads at once.")]
    [Min(1)] public int maxConcurrentJobs = 4;
    [Tooltip("Max chunks applied (mesh created) per frame.")]
    [Min(1)] public int maxAppliesPerFrame = 2;
    [Min(0.1f)] public float applyTimeBudgetMs = 3f;

    [Header("LOD")]
    [Min(1)] public int nearResolution = 32;
    [Min(1)] public int midResolution = 16;
    [Min(1)] public int farResolution = 8;
    [Min(1)] public float midLODDistance = 2.5f;
    [Min(1)] public float farLODDistance = 4f;
    [Min(0.1f)] public float lodRefreshInterval = 0.5f;

    [Header("Terrain Shape (macros)")]
    public int seed = 12345;
    [Min(0f)] public float heightScale = 15f;
    [Min(0.0001f)] public float continentScale = 0.0025f;
    [Min(0.0001f)] public float hillScale = 0.012f;
    [Min(0.0001f)] public float detailScale = 0.05f;
    [Range(0f, 1f)] public float ridgeStrength = 0.0f;
    [Range(0f, 1f)] public float valleyDepth = 0.5f;
    [Min(0f)] public float baseHeight = 0f;

    [Header("Material Assignment (8 slots, in order)")]
    public Material grassMaterial;   // 0
    public Material dirtMaterial;    // 1
    public Material mudMaterial;     // 2
    public Material sandMaterial;    // 3
    public Material gravelMaterial;  // 4
    public Material rockMaterial;    // 5
    public Material snowMaterial;    // 6
    public Material slateMaterial;   // 7

    [Header("Material Rules")]
    [Range(0f, 1f)] public float rockSlope = 0.72f;
    [Range(0f, 1f)] public float slateSlope = 0.55f;
    [Min(0f)] public float snowHeight = 15f;
    [Min(0f)] public float sandHeight = 1f;
    [Min(0f)] public float mudHeight = 3f;
    [Min(0.0001f)] public float materialNoiseScale = 0.08f;

    [Header("Geometry")]
    public bool alternateDiagonals = true;
    [Tooltip("REQUIRED if the player walks on terrain. Colliders are async-safe but cost main-thread time.")]
    public bool generateColliders = true;
    public bool castShadows = false;
    public bool receiveShadows = true;

    [Header("Camera Culling")]
    public bool useManualFrustumCulling = true;
    [Min(0.05f)] public float cullingRefreshInterval = 0.2f;
    [Min(0f)] public float verticalCullingPadding = 60f;

    [Header("Spawn / Anti-Clip")]
    [Tooltip("If true, the player is held above ground until the spawn chunk collider exists.")]
    public bool guardPlayerUntilSpawnReady = true;
    [Tooltip("If the player falls more than this below terrain, snap them up.")]
    [Min(0f)] public float clipRescueDepth = 3f;

    // ------------------------------------------------------------

    private class Chunk
    {
        public Vector2Int coordinate;
        public GameObject gameObject;
        public Mesh mesh;
        public MeshRenderer renderer;
        public MeshCollider collider;
        public int lod;
        public Bounds worldBounds;
        public bool colliderReady;
    }

    private class HeightJobResult
    {
        public Vector2Int coordinate;
        public int lod;
        public int resolution;
        public Vector3[] verts;
        public Vector3[] normals;
        public Vector2[] uvs;
        public int[][] tris; // 8 submeshes
    }

    private readonly Dictionary<Vector2Int, Chunk> chunks = new();
    private readonly Queue<Vector2Int> buildQueue = new();
    private readonly HashSet<Vector2Int> queued = new();

    // In-flight background jobs
    private readonly Dictionary<Vector2Int, Task<HeightJobResult>> inFlight = new();
    private readonly Queue<HeightJobResult> completed = new();

    private Plane[] cameraPlanes;
    private Vector2Int lastPlayerChunk;
    private float nextLODEvaluation;
    private float nextCullingEvaluation;

    private Material[] materialSlots;

    // Player safety
    private Rigidbody playerBody;
    private bool spawnReady;
    private bool playerFrozen;

    private volatile bool shuttingDown;

    private void OnEnable()
    {
        if (target == null) { Debug.LogError("RotatedPlaneTerrain: Assign a target Transform."); enabled = false; return; }
        if (terrainCamera == null) terrainCamera = Camera.main;
        if (terrainCamera == null) { Debug.LogError("RotatedPlaneTerrain: No camera assigned or tagged MainCamera."); enabled = false; return; }

        materialSlots = new Material[]
        {
            grassMaterial, dirtMaterial, mudMaterial, sandMaterial,
            gravelMaterial, rockMaterial, snowMaterial, slateMaterial
        };
        for (int i = 0; i < 8; i++)
            if (materialSlots[i] == null) Debug.LogWarning($"RotatedPlaneTerrain: Material slot {i} is null.");

        playerBody = target.GetComponent<Rigidbody>();
        if (guardPlayerUntilSpawnReady) FreezePlayer(true);

        lastPlayerChunk = GetPlayerChunk();
        spawnReady = false;
        shuttingDown = false;
        RefreshStreaming();
    }

    private void OnDisable()
    {
        shuttingDown = true;
        // Wait for tasks to finish (don't block long — they're short)
        foreach (var kv in inFlight)
            try { kv.Value.Wait(50); } catch { }
        inFlight.Clear();
        completed.Clear();
    }

    private void Update()
    {
        if (target == null || terrainCamera == null) return;

        PumpCompletedJobs();

        // Build queue (enqueue new coords up to maxConcurrentJobs)
        PumpBuildQueue();

        Vector2Int currentChunk = GetPlayerChunk();
        if (currentChunk != lastPlayerChunk)
        {
            lastPlayerChunk = currentChunk;
            RefreshStreaming();
        }

        if (Time.time >= nextLODEvaluation)
        {
            nextLODEvaluation = Time.time + lodRefreshInterval;
            UpdateLODs();
        }

        if (useManualFrustumCulling && Time.time >= nextCullingEvaluation)
        {
            nextCullingEvaluation = Time.time + cullingRefreshInterval;
            UpdateCulling();
        }

        if (guardPlayerUntilSpawnReady && !spawnReady)
            CheckSpawnReady();

        if (spawnReady && clipRescueDepth > 0f)
            RescuePlayerFromClip();
    }

    // ------------------------------------------------------------
    // STREAMING
    // ------------------------------------------------------------

    private Vector2Int GetPlayerChunk()
    {
        Vector3 p = target.position;
        return new Vector2Int(
            Mathf.FloorToInt(p.x / chunkSize),
            Mathf.FloorToInt(p.z / chunkSize));
    }

    private Vector3 GetChunkOrigin(Vector2Int c) =>
        new Vector3(c.x * chunkSize, transform.position.y, c.y * chunkSize);

    private void RefreshStreaming()
    {
        Vector2Int center = GetPlayerChunk();

        List<Vector2Int> removals = null;
        foreach (var pair in chunks)
        {
            int dx = Mathf.Abs(pair.Key.x - center.x);
            int dz = Mathf.Abs(pair.Key.y - center.y);
            if (Mathf.Max(dx, dz) > unloadDistance)
                (removals ??= new List<Vector2Int>()).Add(pair.Key);
        }
        if (removals != null)
            foreach (var c in removals) RemoveChunk(c);

        buildQueue.Clear();
        queued.Clear();

        List<Vector2Int> candidates = new();
        for (int z = -renderDistance; z <= renderDistance; z++)
            for (int x = -renderDistance; x <= renderDistance; x++)
            {
                Vector2Int c = center + new Vector2Int(x, z);
                if (!chunks.ContainsKey(c) && !inFlight.ContainsKey(c))
                    candidates.Add(c);
            }

        candidates.Sort((a, b) =>
            (a - center).sqrMagnitude.CompareTo((b - center).sqrMagnitude));

        foreach (var c in candidates)
            if (queued.Add(c)) buildQueue.Enqueue(c);
    }

    // ------------------------------------------------------------
    // BACKGROUND JOB PUMP
    // ------------------------------------------------------------

    private void PumpBuildQueue()
    {
        while (buildQueue.Count > 0 && inFlight.Count < maxConcurrentJobs)
        {
            Vector2Int coordinate = buildQueue.Dequeue();
            queued.Remove(coordinate);

            if (chunks.ContainsKey(coordinate) || inFlight.ContainsKey(coordinate))
                continue;

            Vector2Int playerChunk = GetPlayerChunk();
            if (Mathf.Max(
                Mathf.Abs(coordinate.x - playerChunk.x),
                Mathf.Abs(coordinate.y - playerChunk.y)
            ) > renderDistance) continue;

            int lod = GetLOD(coordinate);
            int resolution = GetResolution(lod);

            // Capture everything the background thread needs (no Unity APIs off-thread)
            int sSeed = seed;
            float sHeightScale = heightScale;
            float sContinentScale = continentScale;
            float sHillScale = hillScale;
            float sDetailScale = detailScale;
            float sRidge = ridgeStrength;
            float sValley = valleyDepth;
            float sBase = baseHeight;
            float sChunkSize = chunkSize;
            float sParentY = transform.position.y;
            Vector3 origin = GetChunkOrigin(coordinate);

            int sRes = resolution;
            bool sAltDiag = alternateDiagonals;
            int sChunkSizeInt = chunkSize;

            // Material params for per-triangle classification
            float sRockSlope = rockSlope;
            float sSlateSlope = slateSlope;
            float sSnowH = snowHeight;
            float sSandH = sandHeight;
            float sMudH = mudHeight;
            float sMatNoise = materialNoiseScale;

            Task<HeightJobResult> task = Task.Run(() =>
            {
                return GenerateHeightJob(
                    coordinate, lod, sRes, sChunkSize,
                    origin, sParentY,
                    sSeed, sHeightScale, sContinentScale, sHillScale,
                    sDetailScale, sRidge, sValley, sBase,
                    sAltDiag,
                    sRockSlope, sSlateSlope, sSnowH, sSandH, sMudH, sMatNoise);
            });

            inFlight[coordinate] = task;
        }

        // Check for completed tasks (no blocking Wait)
        if (inFlight.Count == 0) return;

        List<Vector2Int> done = null;
        foreach (var kv in inFlight)
        {
            if (kv.Value.IsCompleted)
                (done ??= new List<Vector2Int>()).Add(kv.Key);
        }
        if (done == null) return;

        foreach (var c in done)
        {
            Task<HeightJobResult> t = inFlight[c];
            inFlight.Remove(c);
            if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                completed.Enqueue(t.Result);
            else
                Debug.LogWarning($"Terrain job failed for {c}: {t.Exception}");
        }
    }

    private void PumpCompletedJobs()
    {
        if (completed.Count == 0) return;

        float start = Time.realtimeSinceStartup;
        int applied = 0;

        while (completed.Count > 0 && applied < maxAppliesPerFrame)
        {
            if ((Time.realtimeSinceStartup - start) * 1000f >= applyTimeBudgetMs)
                break;

            HeightJobResult result = completed.Dequeue();

            if (chunks.ContainsKey(result.coordinate))
                continue; // stale

            ApplyResult(result);
            applied++;
        }
    }

    // ------------------------------------------------------------
    // APPLY (main thread only)
    // ------------------------------------------------------------

    private void ApplyResult(HeightJobResult r)
    {
        GameObject chunkObject = new GameObject($"Terrain_{r.coordinate.x}_{r.coordinate.y}");
        chunkObject.transform.SetParent(transform, false);
        chunkObject.transform.position = GetChunkOrigin(r.coordinate);

        Mesh mesh = new Mesh
        {
            name = $"TerrainMesh_{r.coordinate.x}_{r.coordinate.y}",
            indexFormat = r.verts.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
        };
        mesh.SetVertices(r.verts);
        mesh.SetNormals(r.normals);
        mesh.SetUVs(0, r.uvs);
        mesh.subMeshCount = 8;
        for (int i = 0; i < 8; i++)
            mesh.SetTriangles(r.tris[i], i, false);
        mesh.RecalculateBounds();

        MeshFilter mf = chunkObject.AddComponent<MeshFilter>();
        mf.sharedMesh = mesh;

        MeshRenderer mr = chunkObject.AddComponent<MeshRenderer>();
        mr.sharedMaterials = materialSlots;
        mr.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        mr.receiveShadows = receiveShadows;

        Chunk chunk = new Chunk
        {
            coordinate = r.coordinate,
            gameObject = chunkObject,
            mesh = mesh,
            renderer = mr,
            lod = r.lod,
            colliderReady = false
        };

        if (generateColliders)
        {
            MeshCollider mc = chunkObject.AddComponent<MeshCollider>();
            mc.sharedMesh = mesh;
            chunk.collider = mc;
            chunk.colliderReady = true;
        }

        chunk.worldBounds = mesh.bounds;
        chunk.worldBounds.center += chunkObject.transform.position;
        chunk.worldBounds.Expand(new Vector3(0f, verticalCullingPadding * 2f, 0f));

        chunks[r.coordinate] = chunk;
    }

    private void RemoveChunk(Vector2Int coordinate)
    {
        if (!chunks.TryGetValue(coordinate, out Chunk chunk)) return;
        if (chunk.mesh != null) { Object.Destroy(chunk.mesh); chunk.mesh = null; }
        if (chunk.gameObject != null) Object.Destroy(chunk.gameObject);
        chunks.Remove(coordinate);
    }

    // ------------------------------------------------------------
    // LOD
    // ------------------------------------------------------------

    private int GetLOD(Vector2Int coordinate)
    {
        Vector2Int playerChunk = GetPlayerChunk();
        float d = Vector2.Distance(coordinate, playerChunk);
        if (d >= farLODDistance) return 2;
        if (d >= midLODDistance) return 1;
        return 0;
    }

    private int GetResolution(int lod)
    {
        if (lod == 0) return Mathf.Max(1, nearResolution);
        if (lod == 1) return Mathf.Max(1, midResolution);
        return Mathf.Max(1, farResolution);
    }

    private void UpdateLODs()
    {
        foreach (var pair in chunks)
        {
            int newLOD = GetLOD(pair.Key);
            if (newLOD == pair.Value.lod) continue;

            // Kick off a background rebuild — don't destroy the old chunk yet.
            // For simplicity we drop the old and let streaming re-fetch; if you
            // want zero-pop LOD transitions, keep old chunk until result arrives.
            Vector2Int c = pair.Key;
            Chunk ch = pair.Value;
            if (inFlight.ContainsKey(c)) continue;

            // Remove old chunk, enqueue rebuild
            RemoveChunk(c);
            if (queued.Add(c)) buildQueue.Enqueue(c);
        }
    }

    // ------------------------------------------------------------
    // BACKGROUND HEIGHT JOB (no Unity APIs that require main thread
    // EXCEPT Mathf.PerlinNoise which IS thread-safe in Unity 2018+;
    // if you target older, swap to a custom noise function.)
    // ------------------------------------------------------------

    private static HeightJobResult GenerateHeightJob(
        Vector2Int coordinate, int lod, int resolution, int chunkSize,
        Vector3 origin, float parentY,
        int seed, float heightScale,
        float continentScale, float hillScale, float detailScale,
        float ridgeStrength, float valleyDepth, float baseHeight,
        bool altDiag,
        float rockSlope, float slateSlope, float snowH, float sandH, float mudH,
        float matNoiseScale)
    {
        int resPlus1 = resolution + 1;
        int vertexCount = resPlus1 * resPlus1;
        Vector3[] verts = new Vector3[vertexCount];
        Vector3[] normals = new Vector3[vertexCount];
        Vector2[] uvs = new Vector2[vertexCount];
        float step = (float)chunkSize / resolution;

        // 1) Sample heights
        for (int z = 0; z <= resolution; z++)
        {
            float lz = z * step;
            for (int x = 0; x <= resolution; x++)
            {
                float lx = x * step;
                float worldX = origin.x + lx;
                float worldZ = origin.z + lz;
                float h = SampleHeightStatic(worldX, worldZ,
                    seed, heightScale, continentScale, hillScale, detailScale,
                    ridgeStrength, valleyDepth, baseHeight);
                int idx = z * resPlus1 + x;
                verts[idx] = new Vector3(lx, h - parentY, lz);
                uvs[idx] = new Vector2(lx, lz) / 8f;
                normals[idx] = Vector3.up;
            }
        }

        // 2) Smooth normals via height gradient
        for (int z = 0; z <= resolution; z++)
        {
            for (int x = 0; x <= resolution; x++)
            {
                int idx = z * resPlus1 + x;
                float hL = verts[z * resPlus1 + Mathf.Max(x - 1, 0)].y;
                float hR = verts[z * resPlus1 + Mathf.Min(x + 1, resolution)].y;
                float hD = verts[Mathf.Max(z - 1, 0) * resPlus1 + x].y;
                float hU = verts[Mathf.Min(z + 1, resolution) * resPlus1 + x].y;
                normals[idx] = new Vector3(hL - hR, 2f * step, hD - hU).normalized;
            }
        }

        // 3) Triangles per submesh
        List<int>[] tris = new List<int>[8];
        for (int i = 0; i < 8; i++) tris[i] = new List<int>(resolution * resolution * 6 / 8 + 16);

        for (int z = 0; z < resolution; z++)
        {
            for (int x = 0; x < resolution; x++)
            {
                int i0 = z * resPlus1 + x;
                int i1 = i0 + 1;
                int i2 = i0 + resPlus1;
                int i3 = i2 + 1;

                Vector3 p0 = verts[i0], p1 = verts[i1], p2 = verts[i2], p3 = verts[i3];

                bool flip = altDiag && ((x + z) & 1) == 1;

                // (diagonals ignored visually unless you split normal per tri;
                //  we keep them consistent — remove flip var warning)
                AddTri(i0, i2, i1, p0, p2, p1, parentY, origin,
                    rockSlope, slateSlope, snowH, sandH, mudH, matNoiseScale, seed, tris);
                AddTri(i1, i2, i3, p1, p2, p3, parentY, origin,
                    rockSlope, slateSlope, snowH, sandH, mudH, matNoiseScale, seed, tris);
            }
        }

        int[][] triArrays = new int[8][];
        for (int i = 0; i < 8; i++) triArrays[i] = tris[i].ToArray();

        return new HeightJobResult
        {
            coordinate = coordinate,
            lod = lod,
            resolution = resolution,
            verts = verts,
            normals = normals,
            uvs = uvs,
            tris = triArrays
        };
    }

    private static void AddTri(
        int i0, int i1, int i2,
        Vector3 p0, Vector3 p1, Vector3 p2,
        float parentY, Vector3 origin,
        float rockSlope, float slateSlope, float snowH, float sandH, float mudH,
        float matNoiseScale, int seed,
        List<int>[] tris)
    {
        Vector3 normal = Vector3.Cross(p1 - p0, p2 - p0).normalized;
        if (normal.y < 0f) normal = -normal;

        float avgY = (p0.y + p1.y + p2.y) / 3f + parentY;
        float cx = (p0.x + p1.x + p2.x) / 3f + origin.x;
        float cz = (p0.z + p1.z + p2.z) / 3f + origin.z;

        int mat = ChooseMaterialStatic(normal, avgY, cx, cz,
            rockSlope, slateSlope, snowH, sandH, mudH, matNoiseScale, seed);

        tris[mat].Add(i0);
        tris[mat].Add(i1);
        tris[mat].Add(i2);
    }

    private static int ChooseMaterialStatic(
        Vector3 normal, float height, float worldX, float worldZ,
        float rockSlope, float slateSlope, float snowH, float sandH, float mudH,
        float matNoiseScale, int seed)
    {
        float slope = normal.y;
        if (height >= snowH) return 6;
        if (height >= snowH * 0.55f && slope < slateSlope) return 7;
        if (slope < rockSlope) return 5;
        if (height <= sandH) return 3;

        if (height <= mudH)
        {
            float wet = Mathf.PerlinNoise((worldX + seed) * matNoiseScale, (worldZ - seed) * matNoiseScale);
            if (wet > 0.55f) return 2;
        }

        float n = Mathf.PerlinNoise((worldX + seed * 0.1f) * matNoiseScale,
                                    (worldZ + seed * 0.1f) * matNoiseScale);

        if (height > mudH * 1.5f)
        {
            if (n > 0.7f) return 4;
            if (n > 0.55f) return 1;
            if (n < 0.2f) return 1;
        }
        else
        {
            if (n > 0.65f) return 1;
        }
        return 0;
    }

    // ------------------------------------------------------------
    // HEIGHT — static so it can run off-thread
    // ------------------------------------------------------------

    private static float SampleHeightStatic(
        float worldX, float worldZ,
        int seed, float heightScale,
        float continentScale, float hillScale, float detailScale,
        float ridgeStrength, float valleyDepth, float baseHeight)
    {
        float ox = seed * 127.1f;
        float oz = seed * 311.7f;

        float cont = FbmStatic(worldX + ox, worldZ + oz, continentScale, 3, 0.5f, 2f);
        cont = Mathf.Clamp(cont * 1.6f, -1f, 1f);

        float erosion = Fbm01Static(worldX + ox * 1.7f, worldZ + oz * 2.3f, continentScale * 2.5f, 2, 0.5f, 2f);
        float hills = FbmStatic(worldX + ox * 0.3f, worldZ + oz * 0.7f, hillScale, 4, 0.5f, 2f);

        float ridge = 0f;
        if (ridgeStrength > 0f)
        {
            float r = FbmStatic(worldX + ox, worldZ + oz, hillScale * 0.8f, 4, 0.5f, 2f);
            ridge = (1f - Mathf.Abs(r)) * 2f - 1f;
        }

        float detail = FbmStatic(worldX + ox * 2f, worldZ + oz * 2f, detailScale, 2, 0.5f, 2f);

        float base01 = cont * 0.5f + 0.5f;
        float erosionFactor = Mathf.Lerp(0.2f, 1f, erosion);
        erosionFactor = Mathf.Lerp(1f, erosionFactor, valleyDepth);

        float shape = base01 * base01 * (3f - 2f * base01);
        shape *= erosionFactor;

        float mountainH = shape * heightScale;
        float hillH = hills * heightScale * 0.15f;
        float ridgeH = ridge * ridgeStrength * heightScale * 0.5f;
        float detailH = detail * heightScale * 0.03f;

        return baseHeight + mountainH + hillH + ridgeH + detailH;
    }

    private static float FbmStatic(float x, float z, float scale, int octaves, float persistence, float lacunarity)
    {
        float amp = 1f, freq = 1f, total = 0f, ampTotal = 0f;
        for (int i = 0; i < octaves; i++)
        {
            float n = Mathf.PerlinNoise(x * scale * freq, z * scale * freq);
            total += (n * 2f - 1f) * amp;
            ampTotal += amp;
            amp *= persistence;
            freq *= lacunarity;
        }
        return ampTotal > 0f ? total / ampTotal : 0f;
    }

    private static float Fbm01Static(float x, float z, float scale, int octaves, float persistence, float lacunarity)
    {
        float amp = 1f, freq = 1f, total = 0f, ampTotal = 0f;
        for (int i = 0; i < octaves; i++)
        {
            float n = Mathf.PerlinNoise(x * scale * freq, z * scale * freq);
            total += n * amp;
            ampTotal += amp;
            amp *= persistence;
            freq *= lacunarity;
        }
        return ampTotal > 0f ? total / ampTotal : 0f;
    }

    // Public helper for external code (spawner, etc.)
    public float SampleHeight(float worldX, float worldZ) =>
        SampleHeightStatic(worldX, worldZ, seed, heightScale, continentScale,
            hillScale, detailScale, ridgeStrength, valleyDepth, baseHeight);

    // ------------------------------------------------------------
    // PLAYER ANTI-CLIP
    // ------------------------------------------------------------

    private void FreezePlayer(bool freeze)
    {
        if (playerBody == null) return;
        playerBody.isKinematic = freeze;
        playerBody.useGravity = !freeze;
        if (freeze) playerBody.linearVelocity = Vector3.zero;
        playerFrozen = freeze;
    }

    private void CheckSpawnReady()
    {
        Vector2Int spawnChunk = GetPlayerChunk();
        if (chunks.TryGetValue(spawnChunk, out Chunk c) && c.colliderReady)
        {
            spawnReady = true;
            FreezePlayer(false);

            // Snap player onto terrain once, then release.
            if (playerBody != null)
            {
                Vector3 pos = target.position;
                float h = SampleHeight(pos.x, pos.z) + 2f;
                if (pos.y < h) pos.y = h;
                target.position = pos;
                playerBody.linearVelocity = Vector3.zero;
            }
        }
    }

    private void RescuePlayerFromClip()
    {
        Vector3 pos = target.position;
        float ground = SampleHeight(pos.x, pos.z);
        if (pos.y < ground - clipRescueDepth)
        {
            pos.y = ground + 1f;
            target.position = pos;
            if (playerBody != null) playerBody.linearVelocity = Vector3.zero;
        }
    }

    // ------------------------------------------------------------
    // CULLING
    // ------------------------------------------------------------

    private void UpdateCulling()
    {
        if (terrainCamera == null) return;
        cameraPlanes = GeometryUtility.CalculateFrustumPlanes(terrainCamera);
        Vector3 camPos = terrainCamera.transform.position;
        float maxDistSq = (renderDistance * chunkSize) * (renderDistance * chunkSize);

        foreach (var pair in chunks)
        {
            Chunk chunk = pair.Value;
            float distSq = (camPos - chunk.worldBounds.center).sqrMagnitude;
            bool within = distSq <= maxDistSq;
            bool inside = within && GeometryUtility.TestPlanesAABB(cameraPlanes, chunk.worldBounds);
            chunk.renderer.enabled = within && inside;
        }
    }

    private void OnDrawGizmosSelected()
    {
        if (target == null) return;
        Gizmos.color = Color.green;
        Vector2Int center = new Vector2Int(
            Mathf.FloorToInt(target.position.x / chunkSize),
            Mathf.FloorToInt(target.position.z / chunkSize));
        Vector3 origin = GetChunkOrigin(center);
        Gizmos.DrawWireCube(
            origin + new Vector3(chunkSize * 0.5f, 0f, chunkSize * 0.5f),
            new Vector3(chunkSize * (renderDistance * 2 + 1), 10f, chunkSize * (renderDistance * 2 + 1)));
    }
}