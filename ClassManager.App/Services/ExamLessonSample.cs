namespace ClassManager.App.Services;

/// <summary>原创离线样板。讲解数据与个人接口的结构一致，试用时不访问任何模型。</summary>
public static class ExamLessonSample
{
    public static ReadingPaper Create()
    {
        const string evidence = "The curtains kept the windows visible to birds by breaking up the reflection of the trees.";
        const string complex = "When the morning sun reached the glass, the trees appeared to grow inside our school library.";
        return new("英语 · 阅读与语言运用", "英语",
        [
            new("A  ·  A window for birds",
            [
                complex + " A blackbird flew straight towards the leaves and hit the window. It soon recovered, but our class wanted to stop it happening again.",
                "At first we put a single paper bird in the middle of the glass. The next day a sparrow flew into the empty space beside it. We needed a different plan.",
                "Our art teacher suggested making curtains out of short, bright threads. We hung them outside, just a hand’s width apart. " + evidence,
                "For the next six weeks we kept a record. Not a single bird struck the glass. Inside the library, we could still look out and watch them building their nests."
            ], [],
            [
                new("21", "Why did the new curtains work?",
                    ["A. They blocked the morning sun.", "B. They made the glass easier to see.", "C. They kept the birds away from trees.", "D. They covered the whole window."],
                    [], "B", "第三段说细线打断了树木的倒影，使鸟能看见玻璃。", ""),
                new("22", "What did the class do to find out whether their plan worked?",
                    ["A. They kept a record for six weeks.", "B. They measured every window.", "C. They moved the trees.", "D. They counted the nests."],
                    [], "A", "末段第一句交代了观察时长与记录方法。", "")
            ])
            {
                Kind = "阅读理解",
                Notes = new([
                    "晨光照上玻璃时，树木仿佛长在了学校图书馆里。一只乌鸫径直飞向树叶，撞上了玻璃。它很快恢复了，可我们班想阻止这样的事再次发生。",
                    "起初我们在玻璃中间贴了一只纸鸟。第二天，一只麻雀撞上了纸鸟旁的空白处。我们得换个办法。",
                    "美术老师建议用鲜艳的短线做成帘子。我们把线挂在窗外，间隔约一掌宽。帘子打断了树木的倒影，让鸟儿看得见窗玻璃。",
                    "随后的六周，我们一直做记录。没有一只鸟再撞到玻璃。我们仍能从图书馆里望出去，看鸟儿筑巢。"
                ],[
                    new("reflection", "名词，指玻璃上映出的树影。"), new("visible", "形容词，在这里指鸟能看见窗玻璃。"),
                    new("record", "名词，keep a record 表示持续记录观察结果。"), new("struck", "动词 strike 的过去式，这里表示撞上。")
                ],[
                    new(complex, "When 引导时间状语从句，主句中 appear 后接不定式。", "the trees", "appeared", "晨光照上玻璃时，树木仿佛长在了学校图书馆里。"),
                    new(evidence, "keep 后接宾语和形容词补足语。by 后接动名词说明实现方式。", "The curtains", "kept", "帘子打断了树木的倒影，使鸟儿看得见窗玻璃。")
                ],[
                    new("21",evidence,"visible to birds 和选项 B 里的 easier to see 表达相同意思。","A 把阳光误当成碰撞原因。C 没有原文依据。D 与末段仍能望向窗外的描述不符。","先找方法产生的效果，再比较选项中的同义表达。"),
                    new("22","For the next six weeks we kept a record.","six weeks 和 kept a record 与 A 完全对应。","B、C 未提及。D 把观察鸟儿筑巢误解成统计鸟巢。","用时间短语定位，再核对动作。")
                ])
            },
            new("七选五", ["We tried one paper bird. ___36___ So we changed our plan."], [],
                [new("36","选择最适合填入空白处的句子。",["A. It left too much glass unmarked.","B. Summer was finally here.","C. The books arrived later.","D. The nest was empty.","E. It rained all day.","F. We had a new classroom.","G. We started reading."],[],"A","后句说要改变计划，空格处应解释前一个办法的不足。","")]) { Kind = "七选五" },
            new("完形填空", ["We stood quietly by the window to ___41___ the birds. One by one they landed ___42___ on the branches."], [],
                [new("41","选择最恰当的动词。",["A. forget","B. watch","C. lose","D. feed"],[],"B","站在窗边观察，与下句描述鸟儿落在树枝上相呼应。",""),
                 new("42","选择最恰当的副词。",["A. safely","B. sadly","C. heavily","D. rarely"],[],"A","此处强调鸟儿平安落在树枝上。","")]) { Kind = "完形填空", Section = "语言运用 · 第一节" },
            new("语法填空", ["The threads ___56___ (hang) outside the library yesterday. The glass is now much ___57___ (easy) for birds to see."], [],
                [new("56","根据提示词填写正确形式。",[],[],"were hung","yesterday 提示过去时。主语为复数，且与 hang 是被动关系。",""),
                 new("57","根据提示词填写正确形式。",[],[],"easier","much 在这里修饰比较级。","")]) { Kind = "语法填空", Section = "语言运用 · 第二节" }
        ]);
    }
}
