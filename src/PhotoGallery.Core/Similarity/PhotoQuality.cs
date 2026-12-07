using System.Buffers.Binary;

namespace PhotoGallery.Core.Similarity;

/// <summary>How good a photo looks, for the quality filter: none, or good, great or best and up.</summary>
public enum QualityLevel
{
    Any,
    Good,
    Great,
    Best,
}

/// <summary>
/// How good a photo looks, from its CLIP embedding: LAION's improved aesthetic predictor (sac+logos+ava1-l14-linearMSE,
/// Apache 2.0), trained on people's 1–10 ratings of photos and pictures (AVA, Simulacra Aesthetic Captions, LAION
/// Logos) using CLIP ViT-L/14, the same model the gallery uses. Its five layers have no activations between them, so
/// they multiply out into one weight a dimension and a bias (PhotoQuality.bin, made by tools/photo-quality-weights.py).
/// A score is one dot product with the embedding a photo already has: the whole library takes about a second. Everyday
/// phone photos score about 4–5; well lit, well composed ones (a posed family photo with a view, a sunset) 5–6. Older
/// cameras' photos score lower. Videos are scored by their thumbnail.
/// </summary>
public static class PhotoQuality
{
    /// <summary>Bumped when the model or the scoring changes: everything is scored again.</summary>
    public const int Version = 1;

    // Tuned on contact sheets of a real library of 220,000 photos (not utility shots): about the best quarter, one in
    // ten and one in thirty. Newer photos pass more often (a quarter of a recent year's photos are great).
    public const double Good = 4.9;
    public const double Great = 5.15;
    public const double Best = 5.4;

    private static readonly Lazy<(double[] Weights, double Bias)> Model = new(Load);

    /// <summary>The score (about 1–10) of a quantized embedding (<see cref="Embedding.Quantize"/>).</summary>
    public static double Score(ReadOnlySpan<sbyte> embedding)
    {
        var (weights, bias) = Model.Value;
        if (embedding.Length != weights.Length) throw new ArgumentException("Wrong size.", nameof(embedding));
        double sum = 0;
        for (var i = 0; i < weights.Length; i++) sum += weights[i] * embedding[i];
        return bias + sum;
    }

    /// <summary>The least score at this level, or null for <see cref="QualityLevel.Any"/>.</summary>
    public static double? Threshold(QualityLevel level) => level switch
    {
        QualityLevel.Good => Good,
        QualityLevel.Great => Great,
        QualityLevel.Best => Best,
        _ => null,
    };

    /// <summary>The highest level a score reaches (<see cref="QualityLevel.Any"/> below good, or not scored).</summary>
    public static QualityLevel LevelOf(double? score) => score switch
    {
        >= Best => QualityLevel.Best,
        >= Great => QualityLevel.Great,
        >= Good => QualityLevel.Good,
        _ => QualityLevel.Any,
    };

    /// <summary>
    /// The stars a photo you've rated needs to reach a threshold: 3 for good, 4 great, 5 best. A rated photo goes by its
    /// stars instead of its score, so one or two stars is never good, however good it looks to the model.
    /// </summary>
    public static int StarsFor(double threshold) => threshold > Great ? 5 : threshold > Good ? 4 : 3;

    /// <summary>
    /// How a photo ranks, best first: the level its stars give it when it's rated (5 best, 4 great, 3 good; 1 or 2 below
    /// every photo not rated), else its score's (<see cref="QualityLevel"/> as a number).
    /// </summary>
    public static int Rank(int rating, double? score) => rating > 0 ? (rating >= 3 ? rating - 2 : -1) : (int)LevelOf(score);

    /// <summary>768 little-endian floats (the weights, for a unit-length embedding) and the bias.</summary>
    private static (double[], double) Load()
    {
        using var stream = typeof(PhotoQuality).Assembly.GetManifestResourceStream("PhotoGallery.Core.Similarity.PhotoQuality.bin")
                           ?? throw new InvalidDataException("PhotoQuality.bin is missing from the build.");
        var bytes = new byte[(Embedding.Dimensions + 1) * sizeof(float)];
        stream.ReadExactly(bytes);
        // Embeddings are stored ×127 (Embedding.Quantize), so each weight is divided by 127 once here.
        var weights = new double[Embedding.Dimensions];
        for (var i = 0; i < weights.Length; i++) weights[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float))) / 127.0;
        return (weights, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(Embedding.Dimensions * sizeof(float))));
    }
}
