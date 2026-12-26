namespace ClassManager.App.Models;

/// <summary>
/// 学生模型：姓名 + 成绩 + 抽签标记。不可变 record，便于在服务间安全传递。
/// </summary>
/// <param name="Tag">
/// 抽签标记：1 = 可被抽到（默认，成绩单里没有 tag 列时全员如此）；
/// 0 = 不可被抽到（随机 / 顺序点名都会跳过；「仅未点名」模式下最后才抽）。
/// 仅为标记，不会隐藏姓名。
/// </param>
public sealed record Student(string Name, double Score, int Tag = 1);
