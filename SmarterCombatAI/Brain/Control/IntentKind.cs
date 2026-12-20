namespace SmarterCombatAI.Control
{
    /// <summary>The simulator uses this order. Native means the brain has set no intent.</summary>
    public enum IntentKind : byte
    {
        Native,
        Idle,
        Move,
        Attack,
        ManTurret,
    }
}
