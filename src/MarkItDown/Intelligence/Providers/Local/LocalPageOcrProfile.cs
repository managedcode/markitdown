namespace MarkItDown.Intelligence.Providers.Local;

/// <summary>The explicitly chosen script profile for an upright page.</summary>
public enum LocalPageOcrProfile
{
    /// <summary>Uses the PaddleOCR v5 Latin recognizer.</summary>
    Latin,

    /// <summary>Uses the PaddlePaddle v5 Cyrillic recognizer, including Ukrainian.</summary>
    Cyrillic
}
