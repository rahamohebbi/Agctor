namespace AgctorSDK.Core.SceneMemory;

/// <summary>
/// How Ollama should phrase Scene Memory so the video, speech, music, and sound models each read their own words.
/// </summary>
public static class DownstreamModelWords
{
    /// <summary>
    /// Speech performs every word it is given. "Emotional peak" is a climax, so a gentle line comes out tense.
    /// </summary>
    public const string Guidance = """
        DOWNSTREAM MODELS READ SCENE MEMORY LITERALLY. Write each job in its own words so they do not borrow each other's cues.
        Video reads the picture: camera, light, and what people and objects do. Do not describe how a voice should feel, and do not describe the score as an action in the picture.
        Speech speaks every word inside <d>[Language] ... </d> and performs that wording. Inside the tags, write only the exact line a person says. Delivery stays outside the tags as a short note such as "soft and calm". Never put "emotional peak", "climax", "intense", "orchestral", or "angry" inside the tags; a gentle line then sounds strained. Do not describe the score inside a speech line.
        Music is one separate sentence that starts with "Music:" and names instruments, tempo, and mood, ending with "instrumental, no vocals" unless someone is singing. A gentle ending is "soft strings, slow tempo, warm and quiet, instrumental, no vocals", not "the score reaches an emotional peak".
        Sound is one separate sentence that starts with "Sound:" naming the physical source, the material, and the space. A camera move or a mouth shape makes no sound, so leave it out.
        """;
}
