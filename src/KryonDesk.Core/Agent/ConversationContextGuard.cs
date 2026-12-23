namespace KryonDesk.Core.Agent;

// Penjaga konsistensi konteks proyek/host/branch agar metadata percakapan tidak berubah saat turn AI sedang berjalan
public static class ConversationContextGuard
{
    public static bool CanMutateWorkspaceContext(bool isGenerating) => !isGenerating;

    public static bool ShouldSyncConversationProject(string? activeConversationId, string? generatingConversationId)
    {
        if (string.IsNullOrWhiteSpace(activeConversationId))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(generatingConversationId))
        {
            return true;
        }

        return !string.Equals(activeConversationId, generatingConversationId, StringComparison.Ordinal);
    }
}
