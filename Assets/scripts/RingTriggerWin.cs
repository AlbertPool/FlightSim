using UnityEngine;
using UnityEngine.SceneManagement;

public class RingTriggerWin : MonoBehaviour
{
    private bool hasTriggered;

    private void OnTriggerEnter(Collider other)
    {
        if (hasTriggered || !IsPlayer(other.transform))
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

    private static bool IsPlayer(Transform other)
    {
        while (other != null)
        {
            if (other.CompareTag("Player"))
                return true;

            other = other.parent;
        }

        return false;
    }
}
