using SmartDocs.Reranking;
using SmartDocs.Reranking.Onnx;
using SmartDocs.TestSupport;

namespace SmartDocs.UnitTests.Reranking;

/// <summary>
/// Integration coverage for the real ONNX cross-encoder. Gated behind
/// <c>RUN_ONNX_INTEGRATION=1</c> plus <c>ONNX_RERANKER_DIR</c>: a folder holding the exported
/// bge-reranker-v2-m3 <c>model.onnx</c> (with its <c>model.onnx_data</c> when the export keeps
/// the weights as external data) and the <c>sentencepiece.bpe.model</c> tokenizer. CI does
/// not ship the model files, so the test is skipped there.
/// </summary>
[Trait("Category", "RealOnnx")]
public sealed class OnnxModelIntegrationTests
{
    private const string GateVar = "RUN_ONNX_INTEGRATION";
    private const string HowToRun = "set ONNX_RERANKER_DIR to a folder with the bge-reranker-v2-m3 model.onnx and sentencepiece.bpe.model";

    [RequiresEnvFact(GateVar, HowToRun)]
    public void Scores_documents_with_real_model()
    {
        var modelDir = Environment.GetEnvironmentVariable("ONNX_RERANKER_DIR");
        Assert.False(string.IsNullOrWhiteSpace(modelDir), "ONNX_RERANKER_DIR must be set when the gate is on.");
        var onnxModelPath = Path.Combine(modelDir!, "model.onnx");
        var sentencePieceModelPath = Path.Combine(modelDir!, "sentencepiece.bpe.model");

        using var model = BgeOnnxCrossEncoderModel.Create(onnxModelPath, sentencePieceModelPath);
        var reranker = new OnnxCrossEncoderReranker(model);

        var scores = model.Score(
            "How many vacation days do I get?",
            ["Employees accrue twenty paid vacation days per year.", "The deployment pipeline is blue-green."]);

        Assert.Equal(2, scores.Count);
        Assert.True(scores[0] > scores[1]);
        Assert.NotNull(reranker);
    }
}
