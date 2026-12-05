
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public class RotatedPlaneTerrain : MonoBehaviour
{
    [Header("Terrain Size")]
    [Min(1)] public int cellsX = 128;
    [Min(1)] public int cellsZ = 128;
    [Min(1)] public int chunkSize = 16;
    [Min(0.1f)] public float cellSize = 2f;

    [Header("Height Generation")]
    public float heightScale = 20f;
    public float noiseScale = 0.035f;
    [Range(1, 8)] public int octaves = 4;
    [Range(0.1f, 1f)] public float persistence = 0.5f;
    [Min(1f)] public float lacunarity = 2f;
    public int seed = 12345;

    [Header("Plane Appearance")]
    [Tooltip("Higher values produce smoother terrain. Lower values produce more angular terrain.")]
    [Range(0f, 1f)] public float heightVariation = 1f;

    [Header("Materials")]
    [Tooltip("0 = Base, 1 = Steep slopes, 2 = High elevation")]
    public Material[] terrainMaterials;

    [Range(0f, 90f)]
    public float steepSlopeAngle = 40f;

    public float highElevation = 15f;

    [Header("Options")]
    public bool generateOnStart = true;
    public bool generateColliders = true;

    private Transform generatedRoot;

    private void Start()
    {
        if (generateOnStart)
            GenerateTerrain();
    }

    [ContextMenu("Generate Terrain")]
    public void GenerateTerrain()
    {
        ClearTerrain();

        GameObject root = new GameObject("GeneratedTerrain");
        root.transform.SetParent(transform, false);
        generatedRoot = root.transform;

        for (int z = 0; z < cellsZ; z += chunkSize)
        {
            for (int x = 0; x < cellsX; x += chunkSize)
            {
                int width = Mathf.Min(chunkSize, cellsX - x);
                int depth = Mathf.Min(chunkSize, cellsZ - z);

                GenerateChunk(x, z, width, depth);
            }
        }
    }

    private void GenerateChunk(
        int startX,
        int startZ,
        int width,
        int depth)
    {
        int materialCount =
            terrainMaterials != null && terrainMaterials.Length > 0
            ? terrainMaterials.Length
            : 1;

        List<Vector3> vertices = new List<Vector3>();
        List<Vector2> uvs = new List<Vector2>();

        List<int>[] triangles = new List<int>[materialCount];

        for (int i = 0; i < materialCount; i++)
            triangles[i] = new List<int>();

        for (int z = 0; z < depth; z++)
        {
            for (int x = 0; x < width; x++)
            {
                int worldX = startX + x;
                int worldZ = startZ + z;

                Vector3 p00 = GetPoint(worldX, worldZ, startX, startZ);
                Vector3 p10 = GetPoint(worldX + 1, worldZ, startX, startZ);
                Vector3 p01 = GetPoint(worldX, worldZ + 1, startX, startZ);
                Vector3 p11 = GetPoint(worldX + 1, worldZ + 1, startX, startZ);

                // Two individually tilted triangular planes per cell.
                AddTriangle(p00, p01, p10, vertices, uvs, triangles);
                AddTriangle(p10, p01, p11, vertices, uvs, triangles);
            }
        }

        Mesh mesh = new Mesh();
        mesh.name = $"TerrainChunk_{startX}_{startZ}";

        if (vertices.Count > 65535)
            mesh.indexFormat = IndexFormat.UInt32;

        mesh.SetVertices(vertices);
        mesh.SetUVs(0, uvs);

        mesh.subMeshCount = materialCount;

        for (int i = 0; i < materialCount; i++)
            mesh.SetTriangles(triangles[i], i);

        // Unique vertices per triangle create flat-shaded facets.
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        GameObject chunk = new GameObject(
            $"Chunk_{startX}_{startZ}");

        chunk.transform.SetParent(generatedRoot, false);

        chunk.transform.localPosition = new Vector3(
            startX * cellSize,
            0f,
            startZ * cellSize
        );

        MeshFilter filter = chunk.AddComponent<MeshFilter>();
        MeshRenderer renderer = chunk.AddComponent<MeshRenderer>();

        filter.sharedMesh = mesh;

        Material[] assignedMaterials = new Material[materialCount];

        for (int i = 0; i < materialCount; i++)
        {
            assignedMaterials[i] =
                terrainMaterials != null &&
                i < terrainMaterials.Length
                ? terrainMaterials[i]
                : null;
        }

        renderer.sharedMaterials = assignedMaterials;

        if (generateColliders)
        {
            MeshCollider collider = chunk.AddComponent<MeshCollider>();
            collider.sharedMesh = mesh;
        }
    }

    private Vector3 GetPoint(
        int x,
        int z,
        int chunkStartX,
        int chunkStartZ)
    {
        float worldX = x * cellSize;
        float worldZ = z * cellSize;

        float height = GetNoiseHeight(worldX, worldZ);

        return new Vector3(
            (x - chunkStartX) * cellSize,
            height,
            (z - chunkStartZ) * cellSize
        );
    }

    private float GetNoiseHeight(float x, float z)
    {
        float amplitude = 1f;
        float frequency = 1f;

        float total = 0f;
        float maxValue = 0f;

        float offsetX = seed * 127.1f;
        float offsetZ = seed * 311.7f;

        for (int i = 0; i < octaves; i++)
        {
            float sampleX =
                (x + offsetX) * noiseScale * frequency;

            float sampleZ =
                (z + offsetZ) * noiseScale * frequency;

            float noise = Mathf.PerlinNoise(sampleX, sampleZ);

            total += noise * amplitude;
            maxValue += amplitude;

            amplitude *= persistence;
            frequency *= lacunarity;
        }

        float normalized = maxValue > 0f
            ? total / maxValue
            : 0f;

        return normalized * heightScale * heightVariation;
    }

    private void AddTriangle(
        Vector3 a,
        Vector3 b,
        Vector3 c,
        List<Vector3> vertices,
        List<Vector2> uvs,
        List<int>[] triangles)
    {
        Vector3 normal = Vector3.Cross(b - a, c - a).normalized;

        // Ensure the surface faces upwards.
        if (normal.y < 0f)
        {
            Vector3 temp = b;
            b = c;
            c = temp;

            normal = -normal;
        }

        int materialIndex = GetMaterialIndex(
            normal,
            (a.y + b.y + c.y) / 3f,
            triangles.Length
        );

        int index = vertices.Count;

        vertices.Add(a);
        vertices.Add(b);
        vertices.Add(c);

        // World-space UVs keep textures continuous across chunks.
        uvs.Add(new Vector2(
            (a.x + transform.position.x) / 5f,
            (a.z + transform.position.z) / 5f
        ));

        uvs.Add(new Vector2(
            (b.x + transform.position.x) / 5f,
            (b.z + transform.position.z) / 5f
        ));

        uvs.Add(new Vector2(
            (c.x + transform.position.x) / 5f,
            (c.z + transform.position.z) / 5f
        ));

        triangles[materialIndex].Add(index);
        triangles[materialIndex].Add(index + 1);
        triangles[materialIndex].Add(index + 2);
    }

    private int GetMaterialIndex(
        Vector3 normal,
        float elevation,
        int materialCount)
    {
        if (materialCount <= 1)
            return 0;

        float slope = Vector3.Angle(normal, Vector3.up);

        if (slope >= steepSlopeAngle && materialCount > 1)
            return 1;

        if (elevation >= highElevation && materialCount > 2)
            return 2;

        return 0;
    }

    [ContextMenu("Clear Terrain")]
    public void ClearTerrain()
    {
        Transform oldRoot = transform.Find("GeneratedTerrain");

        if (oldRoot != null)
        {
            if (Application.isPlaying)
                Destroy(oldRoot.gameObject);
            else
                DestroyImmediate(oldRoot.gameObject);
        }

        generatedRoot = null;
    }
}
