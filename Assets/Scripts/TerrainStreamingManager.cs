
using UnityEngine;
using System.Collections.Generic;

public class TerrainStreamingManager : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private Transform player;

    [Header("Streaming")]
    [SerializeField] private float loadDistance = 250f;
    [SerializeField] private float unloadDistance = 300f;
    [SerializeField] private float updateInterval = 0.5f;

    private readonly List<TerrainChunk> chunks = new();
    private float timer;

    private void Awake()
    {
        Debug.Log("[Streaming] Starting chunk discovery...");

        TerrainChunk[] found =
            FindObjectsByType<TerrainChunk>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None
            );

        chunks.AddRange(found);

        Debug.Log($"[Streaming] CHUNKS FOUND: {found.Length}");

        foreach (TerrainChunk chunk in found)
        {
            Debug.Log(
                $"[Streaming] Found: {chunk.name} | " +
                $"Active: {chunk.gameObject.activeSelf} | " +
                $"Position: {chunk.transform.position}",
                chunk.gameObject
            );
        }

        if (found.Length == 0)
        {
            Debug.LogError(
                "[Streaming] NO CHUNKS FOUND! " +
                "Check that TerrainChunk.cs is attached to chunk roots."
            );
        }
    }

    private void Start()
    {
        if (player == null)
        {
            Debug.LogError("[Streaming] Player reference is missing!");
            enabled = false;
            return;
        }

        if (unloadDistance <= loadDistance)
            unloadDistance = loadDistance + 50f;

        Debug.Log("[Streaming] Manager initialized.");
        UpdateChunks();
    }

    private void Update()
    {
        timer += Time.deltaTime;

        if (timer >= updateInterval)
        {
            timer = 0f;
            UpdateChunks();
        }
    }

    private void UpdateChunks()
    {
        foreach (TerrainChunk chunk in chunks)
        {
            if (chunk == null)
                continue;

            float distance = chunk.DistanceTo(player.position);
            bool loaded = chunk.gameObject.activeSelf;

            if (!loaded && distance <= loadDistance)
            {
                chunk.SetLoaded(true);
                Debug.Log($"[Streaming] LOADED: {chunk.name} ({distance:F1}m)");
            }
            else if (loaded && distance > unloadDistance)
            {
                chunk.SetLoaded(false);
                Debug.Log($"[Streaming] UNLOADED: {chunk.name} ({distance:F1}m)");
            }
        }
    }
}
