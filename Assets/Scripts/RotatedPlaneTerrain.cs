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
    [Min(1)] public int maxConcurrentJobs = 4;
    [Min(1)] public int maxAppliesPerFrame = 2;
    [Min(0.1f)] public float applyTimeBudgetMs = 3f;

    [Header("LOD")]
    [Min(1)] public int nearResolution = 32;
    [Min(1)] public int midResolution = 16;
    [Min(1)] public int farResolution = 8;
    [Min(1)] public float midLODDistance = 2.5f;
    [Min(1)] public float farLODDistance = 4f;
    [Min(0.1f)] public float lodRefreshInterval = 0.5f;

    [Header("Terrain Shape")]
    public int seed = 12345;
    [Min(0f)] public float heightScale = 80f;
    [Min(0.0001f)] public float continentScale = 0.0020f;
    [Min(0.0001f)] public float hillScale = 0.0120f;
    [Min(0.0001f)] public float detailScale = 0.0500f;
    [Range(0f, 1f)] public float ridgeStrength = 0.20f;
    [Range(0f, 1f)] public float valleyDepth = 0.55f;
    [Min(0f)] public float baseHeight = 0f;

    [Header("Material Assignment (8 slots — index 0..7)")]
    public Material grassMaterial;   // 0
    public Material dirtMaterial;    // 1
    public Material mudMaterial;     // 2
    public Material sandMaterial;    // 3
    public Material gravelMaterial;  // 4
    public Material rockMaterial;    // 5
    public Material snowMaterial;    // 6
    public Material slateMaterial;   // 7

    [Header("Material Rules (realistic)")]
    [Range(0f, 1f)] public float rockSlope = 0.55f;   // slope below = rock
    [Range(0f, 1f)] public float slateSlope = 0.40f;  // slope below = slate
    [Min(0f)] public float snowHeight = 45f;
    [Min(0f)] public float snowMaxSlopeInv = 0.70f;   // snow only if slope > 0.7 (i.e. below ~45°)
    [Min(0f)] public float sandHeight = 1.5f;
    [Min(0f)] public float mudHeight = 3.5f;
    [Min(0.0001f)] public float materialNoiseScale = 0.08f;

    [Header("Geometry")]
    public bool generateColliders = true;
    [Tooltip("Only chunks within this LOD get a collider (0 = near only). Reduces stutter massively.")]
    [Range(0, 2)] public int colliderMaxLOD = 0;
    public bool castShadows = false;
    public bool receiveShadows = true;

    [Header("Camera Culling")]
    public bool useManualFrustumCulling = true;
    [Min(0.05f)] public float cullingRefreshInterval = 0.2f;
    [Min(0f)] public float verticalCullingPadding = 60f;

    [Header("Spawn / Anti-Clip")]
    public bool guardPlayerUntilSpawnReady = true;
    [Min(0f)] public float clipRescueDepth = 3f;

    // ------------------------------------------------------------
    // Constants
    // ------------------------------------------------------------
    private const int SUBMESH_COUNT = 3;
    // Map 8 material slots → 3 submeshes
    //   0 grass, 1 dirt, 2 mud, 3 sand, 4 gravel  → submesh 0 (ground)
    //   5 rock, 7 slate                            → submesh 1 (stone)
    //   6 snow                                     → submesh 2 (snow)
    private static readonly int[] MatToSubmesh = { 0, 0, 0, 0, 0, 1, 2, 1 };

    // ------------------------------------------------------------

    private class Chunk
    {
        public Vector2Int coordinate;
        public GameObject gameObject;
        public Mesh mesh;
        public MeshFilter filter;
        public MeshRenderer renderer;
        public MeshCollider collider;
        public int lod;
        public Bounds worldBounds;
        public bool colliderReady;
    }

    // Reusable background-job result (pooled)
    private class HeightJobResult
    {
        public Vector2Int coordinate;
        public int lod;
        public int resolution;
        public Vector3[] verts;
        public Vector3[] normals;
        public Vector4[] tangents;
        public Vector2[] uvs;
        public Color32[] colors;        // per-vertex material index + moisture
        public int[][] tris;            // 3 submeshes
        // Mark as reusable
        public void EnsureSize(int vertexCount)
        {
            if (verts == null || verts.Length != vertexCount)
            {
                verts = new Vector3[vertexCount];
                normals = new Vector3[vertexCount];
                tangents = new Vector4[vertexCount];
                uvs = new Vector2[vertexCount];
                colors = new Color32[vertexCount];
            }
        }
    }

    private readonly Dictionary<Vector2Int, Chunk> chunks = new();
    private readonly Queue<Vector2Int> buildQueue = new();
    private readonly HashSet<Vector2Int> queued = new();
    private readonly Dictionary<Vector2Int, Task<HeightJobResult>> inFlight = new();
    private readonly Queue<HeightJobResult> completed = new();

    // Pools — the fix for RAM balloon
    private readonly Stack<Chunk> freeChunks = new();
    private readonly Stack<HeightJobResult> freeResults = new();

    private Plane[] cameraPlanes;
    private Vector2Int lastPlayerChunk;
    private float nextLODEvaluation;
    private float nextCullingEvaluation;

    private Material[] materialSlots;

    private Rigidbody playerBody;
    private bool spawnReady;

    // ------------------------------------------------------------

    private void OnEnable()
    {
        if (target == null) { Debug.LogError("RotatedPlaneTerrain: Assign a target."); enabled = false; return; }
        if (terrainCamera == null) terrainCamera = Camera.main;
        if (terrainCamera == null) { Debug.LogError("RotatedPlaneTerrain: No camera."); enabled = false; return; }

        // Build 3-material array (only 3 submeshes)
        materialSlots = new Material[3]
        {
            grassMaterial, // submesh 0 ground
            rockMaterial,  // submesh 1 stone
            snowMaterial   // submesh 2 snow
        };

        playerBody = target.GetComponent<Rigidbody>();
        if (guardPlayerUntilSpawnReady) FreezePlayer(true);

        lastPlayerChunk = GetPlayerChunk();
        spawnReady = false;
        RefreshStreaming();
    }

    private void OnDisable()
    {
        foreach (var kv in inFlight)
            try { kv.Value.Wait(50); } catch { }
        inFlight.Clear();
        completed.Clear();
        // free everything
        foreach (var c in chunks.Values) DestroyChunkObject(c);
        chunks.Clear();
        freeChunks.Clear();
        freeResults.Clear();
    }

    private void Update()
    {
        if (target == null || terrainCamera == null) return;

        PumpCompletedJobs();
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
    // Streaming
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
            foreach (var c in removals) UnloadChunk(c);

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
    // Background job pump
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

            // Capture params
            int sSeed = seed;
            float sHeightScale = heightScale;
            float sCont = continentScale;
            float sHill = hillScale;
            float sDetail = detailScale;
            float sRidge = ridgeStrength;
            float sValley = valleyDepth;
            float sBase = baseHeight;
            float sParentY = transform.position.y;
            Vector3 origin = GetChunkOrigin(coordinate);
            int sRes = resolution;
            int sChunkSize = chunkSize;
            float sRockSlope = rockSlope;
            float sSlateSlope = slateSlope;
            float sSnowH = snowHeight;
            float sSnowSlope = snowMaxSlopeInv;
            float sSandH = sandHeight;
            float sMudH = mudHeight;
            float sMatNoise = materialNoiseScale;
            int sChunkSizeInt = chunkSize;

            // Pop a reusable result buffer from the pool
            HeightJobResult reusable = freeResults.Count > 0 ? freeResults.Pop() : new HeightJobResult();
            int vCount = (resolution + 1) * (resolution + 1);
            reusable.EnsureSize(vCount);

            Task<HeightJobResult> task = Task.Run(() =>
            {
                GenerateHeightJob(
                    reusable,
                    coordinate, lod, sRes, sChunkSize,
                    origin, sParentY,
                    sSeed, sHeightScale, sCont, sHill, sDetail,
                    sRidge, sValley, sBase,
                    sRockSlope, sSlateSlope, sSnowH, sSnowSlope,
                    sSandH, sMudH, sMatNoise);
                return reusable;
            });

            inFlight[coordinate] = task;
        }

        if (inFlight.Count == 0) return;

        List<Vector2Int> done = null;
        foreach (var kv in inFlight)
            if (kv.Value.IsCompleted)
                (done ??= new List<Vector2Int>()).Add(kv.Key);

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
            {
                freeResults.Push(result);   // return buffer to pool
                continue;
            }
            ApplyResult(result);
            applied++;
        }
    }

    // ------------------------------------------------------------
    // Apply (main thread) — recycle GameObject & Mesh
    // ------------------------------------------------------------

    private void ApplyResult(HeightJobResult r)
    {
        // Pop a recycled chunk GameObject or create a fresh one once
        Chunk chunk = freeChunks.Count > 0 ? freeChunks.Pop() : CreateRecyclableChunk();

        chunk.coordinate = r.coordinate;
        chunk.lod = r.lod;
        chunk.gameObject.name = $"Terrain_{r.coordinate.x}_{r.coordinate.y}";
        chunk.gameObject.transform.position = GetChunkOrigin(r.coordinate);
        chunk.gameObject.transform.SetParent(transform, false);
        chunk.gameObject.SetActive(true);

        // Reuse the Mesh — write into its existing buffers
        Mesh mesh = chunk.mesh;
        if (mesh.vertexCount != r.verts.Length)
        {
            // Resolution changed (LOD) — rebuild internal buffers
            mesh.Clear();
        }
        mesh.indexFormat = r.verts.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.SetVertices(r.verts);
        mesh.SetNormals(r.normals);
        mesh.SetTangents(r.tangents);
        mesh.SetUVs(0, r.uvs);
        mesh.SetColors(r.colors);
        mesh.subMeshCount = SUBMESH_COUNT;
        for (int i = 0; i < SUBMESH_COUNT; i++)
            mesh.SetTriangles(r.tris[i], i, false);
        mesh.RecalculateBounds();

        // Renderer
        chunk.renderer.sharedMaterials = materialSlots;
        chunk.renderer.enabled = true;

        // Collider only for near LOD (fixes stutter)
        if (generateColliders && r.lod <= colliderMaxLOD)
        {
            if (chunk.collider == null)
                chunk.collider = chunk.gameObject.AddComponent<MeshCollider>();
            chunk.collider.sharedMesh = null;
            chunk.collider.sharedMesh = mesh;
            chunk.colliderReady = true;
        }
        else
        {
            if (chunk.collider != null)
            {
                chunk.collider.sharedMesh = null;
                Destroy(chunk.collider);
                chunk.collider = null;
            }
            chunk.colliderReady = false;
        }

        chunk.worldBounds = mesh.bounds;
        chunk.worldBounds.center += chunk.gameObject.transform.position;
        chunk.worldBounds.Expand(new Vector3(0f, verticalCullingPadding * 2f, 0f));

        chunks[r.coordinate] = chunk;

        // Return result buffer to pool
        freeResults.Push(r);
    }

    private Chunk CreateRecyclableChunk()
    {
        GameObject go = new GameObject("Terrain_Recycled");
        go.transform.SetParent(transform, false);
        MeshFilter mf = go.AddComponent<MeshFilter>();
        MeshRenderer mr = go.AddComponent<MeshRenderer>();
        mr.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        mr.receiveShadows = receiveShadows;
        Mesh mesh = new Mesh { name = "TerrainMesh" };
        mf.sharedMesh = mesh;

        return new Chunk
        {
            gameObject = go,
            mesh = mesh,
            filter = mf,
            renderer = mr
        };
    }

    private void UnloadChunk(Vector2Int coordinate)
    {
        if (!chunks.TryGetValue(coordinate, out Chunk chunk)) return;
        chunks.Remove(coordinate);

        // Return to pool — DON'T destroy
        chunk.gameObject.SetActive(false);
        freeChunks.Push(chunk);
    }

    private void DestroyChunkObject(Chunk c)
    {
        if (c.gameObject != null) Object.Destroy(c.gameObject);
        if (c.mesh != null) Object.Destroy(c.mesh);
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
        // Collect first — this fixes "Collection was modified"
        List<Vector2Int> toRebuild = null;

        foreach (var pair in chunks)
        {
            if (inFlight.ContainsKey(pair.Key)) continue;
            int newLOD = GetLOD(pair.Key);
            if (newLOD == pair.Value.lod) continue;
            (toRebuild ??= new List<Vector2Int>()).Add(pair.Key);
        }

        if (toRebuild == null) return;

        foreach (var c in toRebuild)
        {
            UnloadChunk(c);             // returns chunk to pool
            if (queued.Add(c)) buildQueue.Enqueue(c);
        }
    }

    // ------------------------------------------------------------
    // Background height job
    // ------------------------------------------------------------

    private static void GenerateHeightJob(
        HeightJobResult r,
        Vector2Int coordinate, int lod, int resolution, int chunkSize,
        Vector3 origin, float parentY,
        int seed, float heightScale,
        float continentScale, float hillScale, float detailScale,
        float ridgeStrength, float valleyDepth, float baseHeight,
        float rockSlope, float slateSlope, float snowH, float snowSlope,
        float sandH, float mudH, float matNoiseScale)
    {
        int resPlus1 = resolution + 1;
        int vCount = resPlus1 * resPlus1;
        r.EnsureSize(vCount);
        r.coordinate = coordinate;
        r.lod = lod;
        r.resolution = resolution;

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
                float h = SampleHeightStatic(worldX, worldZ, seed, heightScale,
                    continentScale, hillScale, detailScale, ridgeStrength, valleyDepth, baseHeight);
                int idx = z * resPlus1 + x;
                r.verts[idx] = new Vector3(lx, h - parentY, lz);
                r.uvs[idx] = new Vector2(lx, lz) / 8f;
                r.normals[idx] = Vector3.up;
                r.tangents[idx] = new Vector4(1, 0, 0, 1);
            }
        }

        // 2) Normals via height gradient
        for (int z = 0; z <= resolution; z++)
        {
            for (int x = 0; x <= resolution; x++)
            {
                int idx = z * resPlus1 + x;
                float hL = r.verts[z * resPlus1 + Mathf.Max(x - 1, 0)].y;
                float hR = r.verts[z * resPlus1 + Mathf.Min(x + 1, resolution)].y;
                float hD = r.verts[Mathf.Max(z - 1, 0) * resPlus1 + x].y;
                float hU = r.verts[Mathf.Min(z + 1, resolution) * resPlus1 + x].y;
                Vector3 n = new Vector3(hL - hR, 2f * step, hD - hU).normalized;
                r.normals[idx] = n;
                // Tangent along +U (approx +X for tangent-space)
                Vector3 t = new Vector3(1, 0, 0);
                Vector3 tangent = (t - n * Vector3.Dot(n, t)).normalized;
                r.tangents[idx] = new Vector4(tangent.x, tangent.y, tangent.z, 1f);
            }
        }

        // 3) Material classify per vertex (baked into vertex color)
        //    R = material index (0-7)
        //    G = moisture noise (for shader)
        //    B = 0 (reserved)
        //    A = 255
        // NOTE: material is per-vertex, but submesh assignment is per-triangle.
        //       A vertex can touch triangles of two materials — that's the
        //       nature of an indexed mesh. To keep material boundaries crisp
        //       we duplicate vertices per material boundary. Simpler approach:
        //       pick the dominant material per vertex and use vertex color to
        //       blend in-shader. This keeps the mesh indexed and cheap.
        for (int z = 0; z <= resolution; z++)
        {
            for (int x = 0; x <= resolution; x++)
            {
                int idx = z * resPlus1 + x;
                float lx = x * step;
                float lz = z * step;
                float worldX = origin.x + lx;
                float worldZ = origin.z + lz;
                float worldY = r.verts[idx].y + parentY;
                Vector3 n = r.normals[idx];
                float moisture = Mathf.PerlinNoise((worldX + seed) * matNoiseScale,
                                                   (worldZ - seed) * matNoiseScale);
                byte mat = (byte)ChooseMaterialStatic(n, worldY, worldX, worldZ,
                    rockSlope, slateSlope, snowH, snowSlope, sandH, mudH,
                    matNoiseScale, seed);
                r.colors[idx] = new Color32(mat, (byte)(moisture * 255f), 0, 255);
            }
        }

        // 4) Triangles — 3 submeshes by vertex material
        if (r.tris == null) r.tris = new int[SUBMESH_COUNT][];
        for (int i = 0; i < SUBMESH_COUNT; i++) r.tris[i] = new int[resolution * resolution * 6 / 8 + 32 * 6];

        // Build local growable lists (avoid alloc each frame: use arrays and a counter)
        // For simplicity and safety, use lists and copy back.
        List<int>[] lists = new List<int>[SUBMESH_COUNT];
        for (int i = 0; i < SUBMESH_COUNT; i++) lists[i] = new List<int>(resolution * resolution * 6 / 3 + 32);

        for (int z = 0; z < resolution; z++)
        {
            for (int x = 0; x < resolution; x++)
            {
                int i0 = z * resPlus1 + x;
                int i1 = i0 + 1;
                int i2 = i0 + resPlus1;
                int i3 = i2 + 1;

                Vector3 p0 = r.verts[i0], p1 = r.verts[i1], p2 = r.verts[i2], p3 = r.verts[i3];

                // Determine submesh from vertex color material
                int sub0 = MatToSubmesh[r.colors[i0].r];
                int sub1 = MatToSubmesh[r.colors[i1].r];
                int sub2 = MatToSubmesh[r.colors[i2].r];
                int sub3 = MatToSubmesh[r.colors[i3].r];

                // Triangle A (i0,i2,i1) → submesh = most common of the 3
                int triASub = MostCommon(sub0, sub2, sub1);
                lists[triASub].Add(i0); lists[triASub].Add(i2); lists[triASub].Add(i1);

                // Triangle B (i1,i2,i3)
                int triBSub = MostCommon(sub1, sub2, sub3);
                lists[triBSub].Add(i1); lists[triBSub].Add(i2); lists[triBSub].Add(i3);
            }
        }

        for (int i = 0; i < SUBMESH_COUNT; i++)
        {
            if (r.tris[i].Length != lists[i].Count)
                r.tris[i] = new int[lists[i].Count];
            lists[i].CopyTo(r.tris[i]);
        }
    }

    private static int MostCommon(int a, int b, int c)
    {
        if (a == b || a == c) return a;
        if (b == c) return b;
        return a;
    }

    private static int ChooseMaterialStatic(
        Vector3 normal, float height, float worldX, float worldZ,
        float rockSlope, float slateSlope, float snowH, float snowSlope,
        float sandH, float mudH, float matNoiseScale, int seed)
    {
        float slope = normal.y;   // 1 = flat, 0 = vertical

        // --------- SNOW ---------
        // High elevation, must be relatively flat (snow doesn't cling to cliffs)
        if (height >= snowH && slope >= snowSlope)
            return 6;

        // High but steep → slate (bare rock face)
        if (height >= snowH * 0.75f && slope < slateSlope)
            return 7;

        // --------- STONE ---------
        // Any steep slope → rock
        if (slope < rockSlope)
            return 5;

        // High + moderate slope → slate
        if (height >= snowH * 0.55f && slope < slateSlope + 0.15f)
            return 7;

        // --------- BEACH ---------
        // Low elevation + flat → sand
        if (height <= sandH && slope > 0.85f)
            return 3;

        // --------- WET ---------
        // Low + moisture → mud
        if (height <= mudH && slope > 0.8f)
        {
            float wet = Mathf.PerlinNoise((worldX + seed) * matNoiseScale,
                                          (worldZ - seed) * matNoiseScale);
            if (wet > 0.55f) return 2;
        }

        // --------- SCATTERED ---------
        float n = Mathf.PerlinNoise((worldX + seed * 0.1f) * matNoiseScale,
                                    (worldZ + seed * 0.1f) * matNoiseScale);
        if (height > mudH * 1.5f)
        {
            if (n > 0.70f) return 4;  // gravel patches
            if (n > 0.55f) return 1;  // dirt
        }
        else if (n > 0.65f)
        {
            return 1; // dirt in lowlands
        }

        return 0; // grass
    }

    // ------------------------------------------------------------
    // Height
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
        cont = Mathf.Clamp(cont * 1.8f, -1f, 1f);

        float erosion = Fbm01Static(worldX + ox * 1.7f, worldZ + oz * 2.3f, continentScale * 2.5f, 2, 0.5f, 2f);
        float hills = FbmStatic(worldX + ox * 0.3f, worldZ + oz * 0.7f, hillScale, 4, 0.5f, 2f);

        float ridge = 0f;
        if (ridgeStrength > 0f)
        {
            float rr = FbmStatic(worldX + ox, worldZ + oz, hillScale * 0.8f, 4, 0.5f, 2f);
            ridge = (1f - Mathf.Abs(rr)) * 2f - 1f;
        }

        float detail = FbmStatic(worldX + ox * 2f, worldZ + oz * 2f, detailScale, 2, 0.5f, 2f);

        float base01 = cont * 0.5f + 0.5f;
        float erosionFactor = Mathf.Lerp(1f, Mathf.Lerp(1f, 0.15f, erosion), valleyDepth);
        float mountain01 = base01 * base01 * (3f - 2f * base01);
        float mountainH = mountain01 * heightScale * erosionFactor;
        float hillH = hills * heightScale * 0.25f;
        float ridgeH = ridge * ridgeStrength * heightScale * 0.4f;
        float detailH = detail * 2f;

        return baseHeight + mountainH + hillH + ridgeH + detailH;
    }

    private static float FbmStatic(float x, float z, float scale, int oct, float pers, float lac)
    {
        float amp = 1f, freq = 1f, total = 0f, ampTotal = 0f;
        for (int i = 0; i < oct; i++)
        {
            float n = Mathf.PerlinNoise(x * scale * freq, z * scale * freq);
            total += (n * 2f - 1f) * amp;
            ampTotal += amp;
            amp *= pers; freq *= lac;
        }
        return ampTotal > 0f ? total / ampTotal : 0f;
    }

    private static float Fbm01Static(float x, float z, float scale, int oct, float pers, float lac)
    {
        float amp = 1f, freq = 1f, total = 0f, ampTotal = 0f;
        for (int i = 0; i < oct; i++)
        {
            float n = Mathf.PerlinNoise(x * scale * freq, z * scale * freq);
            total += n * amp; ampTotal += amp;
            amp *= pers; freq *= lac;
        }
        return ampTotal > 0f ? total / ampTotal : 0f;
    }

    public float SampleHeight(float worldX, float worldZ) =>
        SampleHeightStatic(worldX, worldZ, seed, heightScale, continentScale,
            hillScale, detailScale, ridgeStrength, valleyDepth, baseHeight);

    // ------------------------------------------------------------
    // Player anti-clip
    // ------------------------------------------------------------

    private void FreezePlayer(bool freeze)
    {
        if (playerBody == null) return;
        playerBody.isKinematic = freeze;
        playerBody.useGravity = !freeze;
        if (freeze) playerBody.linearVelocity = Vector3.zero;
    }

    private void CheckSpawnReady()
    {
        Vector2Int spawnChunk = GetPlayerChunk();
        if (chunks.TryGetValue(spawnChunk, out Chunk c) && c.colliderReady)
        {
            spawnReady = true;
            FreezePlayer(false);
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
    // Culling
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