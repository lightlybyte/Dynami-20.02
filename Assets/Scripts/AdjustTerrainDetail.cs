
using UnityEngine;
using System.Collections.Generic;

[DisallowMultipleComponent]
public sealed class AdjustTerrainDetail : MonoBehaviour
{
    [System.Serializable]
    public struct LODLevel
    {
        [Min(0f)]
        public float distance;

        [Min(0f)]
        public float detailDistance;

        [Min(0.1f)]
        public float heightmapPixelError;
    }

    [Header("References")]
    [SerializeField] private Transform player;

    [Header("LOD Configuration")]
    [SerializeField] private LODLevel[] lodLevels =
    {
        new LODLevel
        {
            distance = 0f,
            detailDistance = 100f,
            heightmapPixelError = 3f
        },
        new LODLevel
        {
            distance = 500f,
            detailDistance = 60f,
            heightmapPixelError = 8f
        },
        new LODLevel
        {
            distance = 1000f,
            detailDistance = 25f,
            heightmapPixelError = 15f
        },
        new LODLevel
        {
            distance = 2000f,
            detailDistance = 0f,
            heightmapPixelError = 30f
        }
    };

    [Header("Performance")]
    [SerializeField, Min(0.01f)]
    private float updateInterval = 0.2f;

    [SerializeField, Min(1)]
    private int terrainsPerFrame = 8;

    [SerializeField, Min(0f)]
    private float hysteresis = 30f;

    [SerializeField, Min(0f)]
    private float movementThreshold = 5f;

    private sealed class TerrainData
    {
        public Terrain terrain;
        public float originalDetailDistance;
        public float originalPixelError;
        public int currentLOD = -1;
    }

    private readonly List<TerrainData> terrainData = new();

    private Vector3 lastPlayerPosition;
    private float timer;
    private int processingIndex;

    private void Awake()
    {
        if (player == null)
        {
            GameObject playerObject =
                GameObject.FindGameObjectWithTag("Player");

            if (playerObject != null)
                player = playerObject.transform;
        }

        RefreshTerrains();

        if (player != null)
            lastPlayerPosition = player.position;
    }

    private void Update()
    {
        if (player == null || terrainData.Count == 0)
            return;

        timer += Time.deltaTime;

        if (timer < updateInterval)
            return;

        timer = 0f;

        Vector3 currentPosition = player.position;

        if ((currentPosition - lastPlayerPosition).sqrMagnitude <
            movementThreshold * movementThreshold)
            return;

        lastPlayerPosition = currentPosition;

        ProcessTerrains();
    }

    public void RefreshTerrains()
    {
        RestoreTerrains();

        terrainData.Clear();

        Terrain[] found = FindObjectsByType<Terrain>(
            FindObjectsSortMode.None
        );

        foreach (Terrain terrain in found)
        {
            if (terrain == null || terrain.terrainData == null)
                continue;

            terrainData.Add(new TerrainData
            {
                terrain = terrain,
                originalDetailDistance =
                    terrain.detailObjectDistance,
                originalPixelError =
                    terrain.heightmapPixelError
            });
        }

        processingIndex = 0;
    }

    private void ProcessTerrains()
    {
        if (lodLevels == null || lodLevels.Length == 0)
            return;

        int processed = 0;

        while (processed < terrainsPerFrame &&
               processed < terrainData.Count)
        {
            if (processingIndex >= terrainData.Count)
                processingIndex = 0;

            TerrainData data = terrainData[processingIndex];

            if (data.terrain != null)
                UpdateTerrain(data);

            processingIndex++;
            processed++;
        }
    }

    private void UpdateTerrain(TerrainData data)
    {
        Vector3 position = player.position;

        Vector3 origin = data.terrain.transform.position;
        Vector3 size = data.terrain.terrainData.size;

        // Closest point on the terrain's horizontal bounds.
        float closestX = Mathf.Clamp(
            position.x, origin.x, origin.x + size.x
        );

        float closestZ = Mathf.Clamp(
            position.z, origin.z, origin.z + size.z
        );

        float distance = Vector2.Distance(
            new Vector2(position.x, position.z),
            new Vector2(closestX, closestZ)
        );

        int targetLOD = GetLOD(distance, data.currentLOD);

        if (targetLOD == data.currentLOD)
            return;

        data.currentLOD = targetLOD;

        LODLevel level = lodLevels[targetLOD];

        data.terrain.detailObjectDistance =
            level.detailDistance;

        data.terrain.heightmapPixelError =
            level.heightmapPixelError;
    }

    private int GetLOD(float distance, int currentLOD)
    {
        int target = 0;

        for (int i = 1; i < lodLevels.Length; i++)
        {
            if (distance >= lodLevels[i].distance)
                target = i;
            else
                break;
        }

        // Hysteresis prevents LOD flickering.
        if (currentLOD >= 0 && currentLOD < lodLevels.Length)
        {
            if (target > currentLOD)
            {
                float boundary = lodLevels[target].distance;

                if (distance < boundary + hysteresis)
                    return currentLOD;
            }
            else if (target < currentLOD)
            {
                float boundary = lodLevels[currentLOD].distance;

                if (distance > boundary - hysteresis)
                    return currentLOD;
            }
        }

        return target;
    }

    private void RestoreTerrains()
    {
        foreach (TerrainData data in terrainData)
        {
            if (data.terrain == null)
                continue;

            data.terrain.detailObjectDistance =
                data.originalDetailDistance;

            data.terrain.heightmapPixelError =
                data.originalPixelError;
        }
    }

    private void OnDisable()
    {
        RestoreTerrains();
    }

    private void OnDestroy()
    {
        RestoreTerrains();
    }
}
