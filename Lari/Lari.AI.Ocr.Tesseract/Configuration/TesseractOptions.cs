namespace Lari.AI.Ocr.Tesseract;

/// <summary>Settings of the Tesseract engine. The engine is created once per process, so these are host settings: <c>AddLariTesseractOcr</c> reads them from <c>Modules:tesseract:DataPath</c> and <c>Modules:tesseract:Language</c> (or the environment variables <c>TESSERACT_DATA_PATH</c> and <c>TESSERACT_LANGUAGE</c>), after any configure delegate.</summary>
public class TesseractOptions
{
    /// <summary>Default of <see cref="DataPath"/>: <c>./tessdata</c>, relative to the working directory of the process.</summary>
    public const string DefaultDataPath = "./tessdata";
    /// <summary>Default of <see cref="Language"/>: <c>eng</c> (English).</summary>
    public const string DefaultLanguage = "eng";

    /// <summary>Folder that holds the Tesseract language data files (<c>*.traineddata</c>). Default <see cref="DefaultDataPath"/>. The engine is created when the OCR service is constructed and needs the data of the configured language there.</summary>
    public string DataPath { get; set; } = DefaultDataPath;
    /// <summary>Tesseract language code, or several joined with <c>+</c> (for example <c>eng</c>, <c>por</c> or <c>eng+por</c>); its data file must exist in <see cref="DataPath"/>. Default <see cref="DefaultLanguage"/>.</summary>
    public string Language { get; set; } = DefaultLanguage;
    /// <summary>An image whose reading is blank or below this confidence (0 to 1) is also read turned by 90, 270 and 180 degrees, and the surest reading is kept. Zero turns it off. Default 0.65.</summary>
    public float RotationRetryBelowConfidence { get; set; } = 0.65f;
    /// <summary>A word holding a digit read below this confidence (0 to 1) is reported as a doubtful value. Zero turns it off. Default 0.85.</summary>
    public float ValueConfidence { get; set; } = 0.85f;
}
