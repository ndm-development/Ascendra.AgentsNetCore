namespace Ascendra.Agents.Domain;

// Estos nombres también se guardan en el navegador y en PostgreSQL.
public enum AppearanceMode { Light, Dark, Pink, Sierra, Aurora, Oceano, Ambar, Kintsugi }

public sealed record AgentAppearance(AppearanceMode Mode, long Revision);
