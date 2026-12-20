using AgyTranslate.Models;

namespace AgyTranslate.Services;

public static class PromptBuilder
{
    public static string BuildTextPrompt(TranslationRequest req)
    {
        return $"Translate the following text into natural, accurate {req.TargetLanguage} (if it is already {req.TargetLanguage}, translate into natural English). " +
               "If the text contains real mathematical/physics/engineering formulas or flattened PDF math variables (e.g. vCD -> $v_{CD}$, vds,LV -> $v_{ds,LV}$, Cr,LV -> $C_{r,LV}$), format them cleanly using $...$ or $$...$$. " +
               "Do NOT turn ordinary programming identifiers (like user_id) or currency amounts (like $100) into LaTeX. Output ONLY the translation:\n\n" +
               req.Text;
    }

    public static string BuildImagePrompt(TranslationRequest req)
    {
        return $"Translate all readable text in this image into natural, accurate {req.TargetLanguage}. " +
               "Faithfully preserve every inline mathematical symbol/subscript in $...$ and every standalone equation in $$...$$. " +
               "If the image contains only mathematical equations without prose, output ONLY the clean LaTeX equations. " +
               "Preserve layout cleanly and output ONLY the result.";
    }
}
