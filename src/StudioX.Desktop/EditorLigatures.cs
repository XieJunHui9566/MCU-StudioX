namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Media.TextFormatting;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;

internal sealed class EditorLigatures : IVisualLineTransformer
{
    private static readonly EditorLigatures LiteralOperators = new();
    private static readonly TextRunTypographyProperties VerilogTypography = new UnjoinedTypography();

    public static void Apply(TextEditor editor, string language)
    {
        var transformers = editor.TextArea.TextView.LineTransformers;
        if (language == "Verilog")
        {
            if (!transformers.Contains(LiteralOperators))
            {
                transformers.Add(LiteralOperators);
            }
        }
        else
        {
            transformers.Remove(LiteralOperators);
        }
    }

    public void Transform(ITextRunConstructionContext context, IList<VisualLineElement> elements)
    {
        // Cascadia Code 等字体用 calt 合并运算符。只调整字形布局，编辑缓冲区和字符偏移保持原值。
        foreach (var element in elements)
        {
            element.TextRunProperties.SetTypographyProperties(VerilogTypography);
        }
    }

    private sealed class UnjoinedTypography : TextRunTypographyProperties
    {
        public override bool StandardLigatures => false;
        public override bool ContextualLigatures => false;
        public override bool DiscretionaryLigatures => false;
        public override bool HistoricalLigatures => false;
        public override bool ContextualAlternates => false;
        public override bool HistoricalForms => false;
        public override bool Kerning => true;
        public override bool CapitalSpacing => false;
        public override bool CaseSensitiveForms => false;
        public override bool StylisticSet1 => false;
        public override bool StylisticSet2 => false;
        public override bool StylisticSet3 => false;
        public override bool StylisticSet4 => false;
        public override bool StylisticSet5 => false;
        public override bool StylisticSet6 => false;
        public override bool StylisticSet7 => false;
        public override bool StylisticSet8 => false;
        public override bool StylisticSet9 => false;
        public override bool StylisticSet10 => false;
        public override bool StylisticSet11 => false;
        public override bool StylisticSet12 => false;
        public override bool StylisticSet13 => false;
        public override bool StylisticSet14 => false;
        public override bool StylisticSet15 => false;
        public override bool StylisticSet16 => false;
        public override bool StylisticSet17 => false;
        public override bool StylisticSet18 => false;
        public override bool StylisticSet19 => false;
        public override bool StylisticSet20 => false;
        public override bool SlashedZero => false;
        public override bool MathematicalGreek => false;
        public override bool EastAsianExpertForms => false;
        public override FontVariants Variants => FontVariants.Normal;
        public override FontCapitals Capitals => FontCapitals.Normal;
        public override FontFraction Fraction => FontFraction.Normal;
        public override FontNumeralStyle NumeralStyle => FontNumeralStyle.Normal;
        public override FontNumeralAlignment NumeralAlignment => FontNumeralAlignment.Normal;
        public override FontEastAsianWidths EastAsianWidths => FontEastAsianWidths.Normal;
        public override FontEastAsianLanguage EastAsianLanguage => FontEastAsianLanguage.Normal;
        public override int StandardSwashes => 0;
        public override int ContextualSwashes => 0;
        public override int StylisticAlternates => 0;
        public override int AnnotationAlternates => 0;
    }
}
