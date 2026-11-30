
using UnityEngine;

public class TerrainChunk : MonoBehaviour
{
    private Bounds chunkBounds;

    public Bounds ChunkBounds => chunkBounds;

    private void Awake()
    {
        CalculateBounds();
    }

    public void CalculateBounds()
    {
        bool hasBounds = false;

        // Unity Terrain support
        Terrain[] terrains =
            GetComponentsInChildren<Terrain>(true);

        foreach (Terrain terrain in terrains)
        {
            Vector3 position = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;

            Bounds bounds = new Bounds(
                position + size * 0.5f,
                size
            );

            Encapsulate(bounds, ref hasBounds);
        }

        // Renderer support
        Renderer[] renderers =
            GetComponentsInChildren<Renderer>(true);

        foreach (Renderer renderer in renderers)
        {
            Encapsulate(renderer.bounds, ref hasBounds);
        }

        // Collider support
        Collider[] colliders =
            GetComponentsInChildren<Collider>(true);

        foreach (Collider collider in colliders)
        {
            Encapsulate(collider.bounds, ref hasBounds);
        }

        if (!hasBounds)
        {
            chunkBounds = new Bounds(
                transform.position,
                Vector3.one
            );

            Debug.LogWarning(
                $"[Chunk] No terrain, renderer or collider found: {name}",
                gameObject
            );
        }
    }

    private void Encapsulate(
        Bounds bounds,
        ref bool hasBounds)
    {
        if (!hasBounds)
        {
            chunkBounds = bounds;
            hasBounds = true;
        }
        else
        {
            chunkBounds.Encapsulate(bounds);
        }
    }

    public float DistanceTo(Vector3 position)
    {
        Vector3 closest = chunkBounds.ClosestPoint(position);

        // Horizontal distance only
        closest.y = 0f;
        position.y = 0f;

        return Vector3.Distance(position, closest);
    }

    public void SetLoaded(bool loaded)
    {
        if (gameObject.activeSelf != loaded)
            gameObject.SetActive(loaded);
    }
}
