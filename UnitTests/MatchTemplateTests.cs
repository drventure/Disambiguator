using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using Disambiguator;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace UnitTests
{
    [TestClass]
    public class MatchTemplateTests
    {
        [TestMethod]
        public void Parse_UsesPrefixBeforeFirstCaseInsensitiveTagAsTitle()
        {
            MatchTemplate template = Parse("Login window{eXe:app}{cTl:field}");

            template.TitlePattern.Should().Be("Login window");
            var matchedTags = new List<MatchTag>();
            template.Matches(delegate(MatchTag tag)
            {
                matchedTags.Add(tag);
                return true;
            }).Should().BeTrue();
            matchedTags.Select(tag => tag.Type).Should().Equal(MatchTagType.Exe, MatchTagType.Ctl);
            matchedTags.Select(tag => tag.Value).Should().Equal("app", "field");
        }

        [TestMethod]
        public void MatchesTitle_RequiresSpecifiedTitleAndAllowsAnUnspecifiedTitle()
        {
            MatchTemplate specifiedTitle = Parse("Login{exe:app}");
            Func<string, string, bool> exactMatch = delegate(string title, string pattern) { return title == pattern; };

            specifiedTitle.MatchesTitle("Login", exactMatch).Should().BeTrue();
            specifiedTitle.MatchesTitle("Other", exactMatch).Should().BeFalse();
            specifiedTitle.MatchesTitle(string.Empty, exactMatch).Should().BeFalse();

            MatchTemplate unspecifiedTitle = Parse("{exe:app}");
            unspecifiedTitle.MatchesTitle(string.Empty, exactMatch).Should().BeTrue();
        }

        [TestMethod]
        public void Matches_ImplicitlyAndsMultipleTagsAndIgnoresWhitespaceBetweenThem()
        {
            MatchTemplate template = Parse("Title{exe:first} \t {CTL:second}  {exe:third}");
            var matchedTags = new List<MatchTag>();

            bool matches = template.Matches(delegate(MatchTag tag)
            {
                matchedTags.Add(tag);
                return tag.Value != "second";
            });

            matches.Should().BeFalse();
            matchedTags.Select(tag => tag.Value).Should().Equal("first", "second");
        }

        [TestMethod]
        public void Matches_IgnoresWhitespaceAroundExplicitOperators()
        {
            MatchTemplate template = Parse("{exe:first}  aNd\t{ctl:second}oR {exe:third}");

            template.Matches(delegate(MatchTag tag) { return tag.Value == "third"; }).Should().BeTrue();
        }

        [TestMethod]
        public void Matches_GivesAndPrecedenceOverOr()
        {
            MatchTemplate template = Parse("{exe:first} OR {ctl:second} AND {exe:third}");

            template.Matches(delegate(MatchTag tag)
            {
                return tag.Value == "second";
            }).Should().BeFalse();
        }

        [TestMethod]
        public void Matches_ParenthesesOverrideDefaultPrecedence()
        {
            MatchTemplate template = Parse("{exe:first} AND ({ctl:second} OR {exe:third})");

            template.Matches(delegate(MatchTag tag)
            {
                return tag.Value == "third";
            }).Should().BeFalse();
        }

        [TestMethod]
        public void Matches_ShortCircuitsBooleanExpressions()
        {
            MatchTemplate template = Parse("{exe:first} OR {ctl:second}");
            var evaluatedTags = new List<MatchTag>();

            bool matches = template.Matches(delegate(MatchTag tag)
            {
                evaluatedTags.Add(tag);
                return tag.Value == "first";
            });

            matches.Should().BeTrue();
            evaluatedTags.Select(tag => tag.Value).Should().Equal("first");
        }

        [TestMethod]
        public void Matches_TitleExeAndCtlSupportMultipleSingleAndMultiCharacterWildcards()
        {
            MatchTemplate template = Parse("Login?*Window{exe:app*?*.exe} AND {ctl:Password?Field*}");

            template.MatchesTitle("Login1 Main Window", SimpleWildcardMatcher.IsMatch).Should().BeTrue();
            template.MatchesTitle("LoginWindow", SimpleWildcardMatcher.IsMatch).Should().BeFalse();

            template.Matches(delegate(MatchTag tag)
            {
                if (tag.Type == MatchTagType.Exe)
                    return SimpleWildcardMatcher.IsMatch("Application.exe", tag.Value);
                return SimpleWildcardMatcher.IsMatch("Password1FieldText", tag.Value);
            }).Should().BeTrue();

            SimpleWildcardMatcher.IsMatch("Password12FieldText", "Password?Field*").Should().BeFalse();
        }

        [TestMethod]
        public void SimpleWildcardStarMatchesAcrossLineBreaksInControlText()
        {
            string controlText = "Lots of stuff here\n\rSign in here\n\r\n\rEnter Code\n\rMore lines follow";

            SimpleWildcardMatcher.IsMatch(controlText, "Sign in here*Enter code").Should().BeTrue();
        }

        [TestMethod]
        public void Parse_PreservesRegexTagValues()
        {
            MatchTemplate template = Parse("{EXE://^quicken\\.exe$//}");

            template.Matches(delegate(MatchTag tag)
            {
                tag.Value.Should().Be("//^quicken\\.exe$//");
                return Regex.IsMatch("QUICKEN.EXE", tag.Value.Substring(2, tag.Value.Length - 4), RegexOptions.IgnoreCase);
            }).Should().BeTrue();
        }

        [TestMethod]
        public void Parse_RejectsMalformedBooleanExpressions()
        {
            MatchTemplate parsed;
            bool containsTags;

            MatchTemplate.TryParse("Title{exe:first} OR", out parsed, out containsTags).Should().BeFalse();
            containsTags.Should().BeTrue();
            MatchTemplate.TryParse("{exe:first} AND ({ctl:second}", out parsed, out containsTags).Should().BeFalse();
        }

        private static MatchTemplate Parse(string expression)
        {
            MatchTemplate template;
            bool containsTags;
            MatchTemplate.TryParse(expression, out template, out containsTags).Should().BeTrue();
            containsTags.Should().BeTrue();
            return template;
        }
    }
}
