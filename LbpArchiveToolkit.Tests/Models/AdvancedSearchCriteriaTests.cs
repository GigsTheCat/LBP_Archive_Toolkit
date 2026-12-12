using LbpArchiveToolkit.Models;
using Xunit;

namespace LbpArchiveToolkit.Tests.Models
{
    public class AdvancedSearchCriteriaTests
    {
        [Fact]
        public void HasActiveFilters_DefaultCriteria_IsFalse()
        {
            // Regression: MaxClearPercentage defaults to 100, so a naive "> 0"
            // check wrongly reported active filters for a default instance.
            Assert.False(new AdvancedSearchCriteria().HasActiveFilters);
        }

        [Fact]
        public void HasActiveFilters_ExclusionAndDateOnlyCriteria_AreTrue()
        {
            // Regression: these fields were omitted from the too-broad search guards,
            // so exclusion-only searches were wrongly blocked as "too broad".
            Assert.True(new AdvancedSearchCriteria { ExcludedCreators = "SomeUser" }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { ExcludedContributors = "SomeUser" }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { ExcludedObjectContributors = "SomeUser" }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { ExcludedLabels = ["x"] }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { ExcludedTags = ["x"] }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { MaxHearts = 500 }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { MaxPlays = 500 }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { PublishedAfter = new DateTime(2020, 1, 1) }.HasActiveFilters);
            Assert.True(new AdvancedSearchCriteria { PublishedBefore = new DateTime(2020, 1, 1) }.HasActiveFilters);
        }

        [Fact]
        public void HasActiveFilters_RelaxedMaxClearPercentage_IsTrue()
        {
            Assert.True(new AdvancedSearchCriteria { MaxClearPercentage = 99 }.HasActiveFilters);
        }
    }
}