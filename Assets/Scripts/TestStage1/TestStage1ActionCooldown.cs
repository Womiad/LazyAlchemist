using UnityEngine;

/// <summary>Shared action pacing for gathering and staff casting.</summary>
public static class TestStage1ActionCooldown
{
    public const float GatherSeconds = 1.25f;
    public const float SkillSeconds = 1.5f;

    private static float gatherReadyAt;
    private static float skillReadyAt;
    private static float synchronySkillMultiplier = 1f;
    private static bool synchronyBonusActive;

    public static bool IsGatherReady => Time.time >= gatherReadyAt;
    public static bool IsSkillReady => Time.time >= skillReadyAt;

    public static bool TryUseGather()
    {
        if (!IsGatherReady) return false;
        gatherReadyAt = Time.time + GatherSeconds;
        return true;
    }

    public static bool TryUseSkill()
    {
        if (!IsSkillReady) return false;
        skillReadyAt = Time.time + SkillSeconds * synchronySkillMultiplier;
        return true;
    }

    public static void SetSynchronySkillMultiplier(bool active, float multiplier = 0.5f)
    {
        float nextMultiplier = active ? Mathf.Clamp(multiplier, 0.1f, 1f) : 1f;
        if (active && !synchronyBonusActive)
            skillReadyAt = Mathf.Min(skillReadyAt, Time.time + SkillSeconds * nextMultiplier);
        synchronyBonusActive = active;
        synchronySkillMultiplier = nextMultiplier;
    }

    public static void Reset()
    {
        gatherReadyAt = skillReadyAt = 0f;
        synchronySkillMultiplier = 1f;
        synchronyBonusActive = false;
    }
}
