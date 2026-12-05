
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public class InfinitePlaneTerrain : MonoBehaviour
{
    [Header("References")]
    public Transform player;

    [Header("Chunk Settings")]
    [Min(8)] public int resolution = 32;
    [Min(1f)] public float chunkSize = 64f;
    [Min(1)] public int renderDistance = 4;

    [Header("Terrain Height")]
    public int seed = 12345;
    [Min(0.001f)] public float noiseScale = 0.015f;
    [Min(0f)] public float heightScale = 35f;
    [Range(1, 8)] public int octaves = 4;
    [Range(0.01f, 1f)] public float persistence = 0.5f;
    [Min(1f)] public float lacunarity = 2f;

    [Header("Terrain Shape")]
    [Range(0f, 1f)] public float ridgeStrength = 0.25f;
    [Range(0f, 1f)] public float detailStrength = 0.15f;

    [Header("Materials")]
    public Material grassMaterial;
    public Material rockMaterial;
    public Material snowMaterial;

    [Range(0f, 90f)]
    public float rockSlope = 38f;

    public float snowHeight = 25f;

    [Header("Performance")]
    public bool generateColliders = true;
    [Min(1)] public int chunksPerFrame = 1;

    private readonly Dictionary<Vector2Int, GameObject> chunks = new();
    private Coroutine generationRoutine;

    private Vector2Int currentPlayerChunk;
    private bool initialized;

    private void Start()
    {
        if (player == null)
        {
            Debug.LogError("InfinitePlaneTerrain: Assign a player Transform.");
            enabled = false;
            return;
        }

        UpdateChunkPosition(true);
    }

    private void Update()
    {
        UpdateChunkPosition(false);
    }

    private void UpdateChunkPosition(bool force)
    {
        Vector2Int position = WorldToChunk(player.position);

        if (!force && position == currentPlayerChunk)
            return;

        currentPlayerChunk = position;
        initialized = true;

        if (generationRoutine != null)
            StopCoroutine(generationRoutine);

        generationRoutine = StartCoroutine(UpdateChunks());
    }

    private Vector2Int WorldToChunk(Vector3 position)
    {
        return new Vector2Int(
            Mathf.FloorToInt(position.x / chunkSize),
            Mathf.FloorToInt(position.z / chunkSize)
        );
    }

    private IEnumerator UpdateChunks()
    {
        // Remove chunks outside the render radius.
        List<Vector2Int> remove = new();

        foreach (var entry in chunks)
        {
            int dx = Mathf.Abs(entry.Key.x - currentPlayerChunk.x);
            int dz = Mathf.Abs(entry.Key.y - currentPlayerChunk.y);

            if (dx > renderDistance || dz > renderDistance)
                remove.Add(entry.Key);
        }

        foreach (Vector2Int key in remove)
        {
            Destroy(chunks[key]);
            chunks.Remove(key);
        }

        // Generate missing chunks, nearest first.
        List<Vector2Int> required = new();

        for (int z = -renderDistance; z <= renderDistance; z++)
        {
            for (int x = -renderDistance; x <= renderDistance; x++)
            {
                Vector2Int coord = currentPlayerChunk +
                    new Vector2Int(x, z);

                if (!chunks.ContainsKey(coord))
                    required.Add(coord);
            }
        }

        required.Sort((a, b) =>
        {
            int da = (a - currentPlayerChunk).sqrMagnitude;
            int db = (b - currentPlayerChunk).sqrMagnitude;
            return da.CompareTo(db);
        });

        int generated = 0;

        foreach (Vector2Int coord in required)
        {
            if (!chunks.ContainsKey(coord))
                GenerateChunk(coord);

            generated++;

            if (generated >= chunksPerFrame)
            {
                generated = 0;
                yield return null;
            }
        }

        generationRoutine = null;
    }

    private void GenerateChunk(Vector2Int coord)
    {
        int side = resolution + 1;
        int vertexCount = side * side;

        Vector3[] vertices = new Vector3[vertexCount];
        Vector2[] uvs = new Vector2[vertexCount];

        float spacing = chunkSize / resolution;

        float originX = coord.x * chunkSize;
        float originZ = coord.y * chunkSize;

        // Generate shared grid vertices.
        for (int z = 0; z < side; z++)
        {
            for (int x = 0; x < side; x++)
            {
                float worldX = originX + x * spacing;
                float worldZ = originZ + z * spacing;

                int index = z * side + x;

                vertices[index] = new Vector3(
                    x * spacing,
                    GetHeight(worldX, worldZ),
                    z * spacing
                );

                uvs[index] = new Vector2(
                    worldX / 8f,
                    worldZ / 8f
                );
            }
        }

        List<int>[] triangles =
        {
            new List<int>(),
            new List<int>(),
            new List<int>()
        };

        // Build rotated triangular planes.
        for (int z = 0; z < resolution; z++)
        {
            for (int x = 0; x < resolution; x++)
            {
                int a = z * side + x;
                int b = a + 1;
                int c = a + side;
                int d = c + 1;

                // Alternate diagonals to avoid a uniform grid appearance.
                if (((x + z + coord.x + coord.y) & 1) == 0)
                {
                    AddTriangle(a, c, b, vertices, triangles);
                    AddTriangle(b, c, d, vertices, triangles);
                }
                else
                {
                    AddTriangle(a, c, d, vertices, triangles);
                    AddTriangle(a, d, b, vertices, triangles);
                }
            }
        }

        Mesh mesh = new Mesh();
        mesh.name = $"Terrain_{coord.x}_{coord.y}";

        if (vertexCount > 65535)
            mesh.indexFormat = IndexFormat.UInt32;

        mesh.vertices = vertices;
        mesh.uv = uvs;

        mesh.subMeshCount = 3;

        for (int i = 0; i < 3; i++)
            mesh.SetTriangles(triangles[i], i, false);

        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        GameObject chunk = new GameObject(
            $"Chunk_{coord.x}_{coord.y}"
        );

        chunk.transform.SetParent(transform, false);

        chunk.transform.position = new Vector3(
            originX,
            transform.position.y,
            originZ
        );

        MeshFilter filter = chunk.AddComponent<MeshFilter>();
        MeshRenderer renderer = chunk.AddComponent<MeshRenderer>();

        filter.sharedMesh = mesh;

        renderer.sharedMaterials = new Material[]
        {
            grassMaterial,
            rockMaterial,
            snowMaterial
        };

        if (generateColliders)
        {
            MeshCollider collider = chunk.AddComponent<MeshCollider>();
            collider.sharedMesh = mesh;
        }

        chunks.Add(coord, chunk);
    }

    private void AddTriangle(
        int a,
        int b,
        int c,
        Vector3[] vertices,
        List<int>[] triangles)
    {
        Vector3 normal = Vector3.Cross(
            vertices[b] - vertices[a],
            vertices[c] - vertices[a]
        ).normalized;

        // Keep winding consistent.
        if (normal.y < 0f)
        {
            int temp = b;
            b = c;
            c = temp;

            normal = -normal;
        }

        float slope = Vector3.Angle(normal, Vector3.up);

        float elevation = (
            vertices[a].y +
            vertices[b].y +
            vertices[c].y
        ) / 3f;

        int materialIndex = 0;

        if (slope >= rockSlope)
            materialIndex = 1;

        if (elevation >= snowHeight)
            materialIndex = 2;

        triangles[materialIndex].Add(a);
        triangles[materialIndex].Add(b);
        triangles[materialIndex].Add(c);
    }

    private float GetHeight(float x, float z)
    {
        float amplitude = 1f;
        float frequency = 1f;

        float total = 0f;
        float maxAmplitude = 0f;

        float offsetX = seed * 127.1f;
        float offsetZ = seed * 311.7f;

        for (int i = 0; i < octaves; i++)
        {
            float sampleX = (x + offsetX) * noiseScale * frequency;
            float sampleZ = (z + offsetZ) * noiseScale * frequency;

            float noise = Mathf.PerlinNoise(sampleX, sampleZ);

            // Optional ridged noise.
            float ridge = 1f - Mathf.Abs(noise * 2f - 1f);

            noise = Mathf.Lerp(noise, ridge, ridgeStrength);

            total += noise * amplitude;
            maxAmplitude += amplitude;

            amplitude *= persistence;
            frequency *= lacunarity;
        }

        float baseHeight = total / maxAmplitude;

        float detail = Mathf.PerlinNoise(
            (x + offsetX) * noiseScale * 4f,
            (z + offsetZ) * noiseScale * 4f
        ) - 0.5f;

        baseHeight += detail * detailStrength;

        // Centre the terrain around approximately zero elevation.
        return (baseHeight - 0.45f) * heightScale;
    }

    public void ClearAllChunks()
    {
        if (generationRoutine != null)
            StopCoroutine(generationRoutine);

        foreach (var entry in chunks)
            Destroy(entry.Value);

        chunks.Clear();
    }

    private void OnDisable()
    {
        if (generationRoutine != null)
            StopCoroutine(generationRoutine);
    }
}
