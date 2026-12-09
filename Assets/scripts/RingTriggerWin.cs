using UnityEngine;
using UnityEngine.SceneManagement;

public class RingTriggerWin : MonoBehaviour
{
    private bool hasTriggered;
    private RingTrigger ring;
    private RingManager ringManager;

    private void Start()
    {
        ring = GetComponent<RingTrigger>();
        if (ring == null)
        {
            Debug.LogError("RingTriggerWin requires a RingTrigger on the same object.", this);
            return;
        }

        ringManager = RingManager.Instance;
        if (ringManager == null)
        {
            Debug.LogError("RingTriggerWin requires a RingManager in the scene.", this);
            return;
        }

        ringManager.RingWasHit += HandleRingWasHit;
    }

    private void OnDestroy()
    {
        if (ringManager != null)
            ringManager.RingWasHit -= HandleRingWasHit;
    }

    private void HandleRingWasHit(RingTrigger hitRing)
    {
        if (hasTriggered || hitRing != ring)
            return;

        hasTriggered = true;

        int currentBuildIndex = SceneManager.GetActiveScene().buildIndex;
        if (currentBuildIndex < 0)
        {
            Debug.LogError("Cannot load the next scene because the active scene is not in Build Settings.", this);
            return;
        }

        int nextBuildIndex = currentBuildIndex + 1;
        if (nextBuildIndex >= SceneManager.sceneCountInBuildSettings)
        {
            Debug.LogError(
                $"There is no enabled scene at build index {nextBuildIndex}. Add the next scene to Build Settings.",
                this
            );
            return;
        }

        SceneManager.LoadSceneAsync(nextBuildIndex);
    }
}
