using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Lights the tracked right hand while its current action is ready.</summary>
public class TestStage1CooldownHandGlow : MonoBehaviour
{
    private const string VrSceneName = "TestStage1_VR";
    private Light handGlow;
    private Renderer glowRenderer;
    private Transform trackedHand;

    private void Update()
    {
        if (SceneManager.GetActiveScene().name != VrSceneName) return;
        if (trackedHand == null)
        {
            foreach (var candidate in FindObjectsByType<Transform>(FindObjectsSortMode.None))
                if (candidate.name == "VRRightControllerTrackingAnchor") { trackedHand = candidate; break; }
            if (trackedHand == null) return;
            var glowObject = new GameObject("RightHandCooldownGlow");
            glowObject.transform.SetParent(trackedHand, false);
            var glowMarker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            glowMarker.name = "ReadyGlowMarker";
            glowMarker.transform.SetParent(trackedHand, false);
            glowMarker.transform.localScale = Vector3.one * 0.045f;
            var markerCollider = glowMarker.GetComponent<Collider>();
            if (markerCollider != null) Destroy(markerCollider);
            glowRenderer = glowMarker.GetComponent<Renderer>();
            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            if (shader != null)
            {
                var material = new Material(shader);
                var glowColor = new Color(0.25f, 1f, 0.62f);
                if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", glowColor);
                if (material.HasProperty("_Color")) material.SetColor("_Color", glowColor);
                if (material.HasProperty("_EmissionColor"))
                {
                    material.EnableKeyword("_EMISSION");
                    material.SetColor("_EmissionColor", glowColor * 2.5f);
                }
                glowRenderer.material = material;
            }
            handGlow = glowObject.AddComponent<Light>();
            handGlow.type = LightType.Point;
            handGlow.color = new Color(0.25f, 1f, 0.62f);
            handGlow.intensity = 2.2f;
            handGlow.range = 0.55f;
            handGlow.shadows = LightShadows.None;
        }

        bool ready = TestStage1HandState.RightHandTool == TestStage1RightHandTool.Staff
            ? TestStage1ActionCooldown.IsSkillReady
            : TestStage1ActionCooldown.IsGatherReady;
        bool visible = trackedHand.gameObject.activeInHierarchy && ready;
        handGlow.enabled = visible;
        if (glowRenderer != null) glowRenderer.enabled = visible;
    }
}
