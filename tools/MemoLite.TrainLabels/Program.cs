using System.Text;
using MemoLite.Core;

// From the repository root: dotnet run --project tools/MemoLite.TrainLabels
Console.OutputEncoding = Encoding.UTF8;
string folder = Path.Combine("data", "label-training");
string output = Path.Combine("src", "MemoLite.Core", "Organizing", "label-model.json");
var trained = LabelTrainer.Train(folder);
File.WriteAllText(output, trained.ToJson(), new UTF8Encoding(false));
var model = new LabelModel(trained);
Console.WriteLine($"학습 메모 {trained.Memos}개, 단서 {trained.Features.Count}개, 모델 {new FileInfo(output).Length / 1024.0:F0} KB");
Console.WriteLine("기준: " + string.Join(", ", trained.Labels.Select((label, k) => $"{label} {trained.Thresholds[k]:F2}")));
foreach (var (name, file) in new[] { ("기준 조정용", "tune"), ("최종 검증용", "test") })
    LabelTrainer.Print(name, LabelTrainer.Evaluate(LabelTrainer.Read(folder, file), memo => LabelTrainer.Classify(model, memo)));
