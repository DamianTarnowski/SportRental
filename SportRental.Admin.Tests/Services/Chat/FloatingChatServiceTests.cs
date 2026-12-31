using AwesomeAssertions;
using SportRental.Admin.Services.Chat;

namespace SportRental.Admin.Tests.Services.Chat;

public sealed class FloatingChatServiceTests
{
    [Fact]
    public void HeardWordsLandBeforeTheAnswerTheyCaused()
    {
        var chat = new FloatingChatService();
        chat.AddUserMessage("Ile mam wosków?");
        chat.AddAssistantMessage("Cztery sztuki.");
        var spokenAt = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow <= spokenAt)
        {
            // Zegar musi ruszyć, żeby kolejna odpowiedź była późniejsza niż wypowiedź.
        }
        chat.AddAssistantMessage("Zmienię stan na sześć. Zapisać?");

        chat.AddHeardMessage("Ustaw stan na sześć.", spokenAt);
        chat.AddHeardMessage("Tak, zapisz.", DateTimeOffset.UtcNow.AddSeconds(1));

        chat.Messages.Select(m => m.Content).Should().Equal(
            "Ile mam wosków?", "Cztery sztuki.", "Ustaw stan na sześć.", "Zmienię stan na sześć. Zapisać?", "Tak, zapisz.");
        chat.Messages.Select(m => m.Index).Should().OnlyHaveUniqueItems();
    }
}
