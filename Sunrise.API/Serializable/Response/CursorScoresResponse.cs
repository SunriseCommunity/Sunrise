using System.Text.Json.Serialization;

namespace Sunrise.API.Serializable.Response;

public class CursorScoresResponse(List<ScoreResponse> scores, int? nextCursor)
{
    [JsonPropertyName("scores")]
    public List<ScoreResponse> Scores { get; set; } = scores;

    [JsonPropertyName("next_cursor")]
    public int? NextCursor { get; set; } = nextCursor;
}
