using MoodyBlues.EditorTools;
using NUnit.Framework;

namespace MoodyBlues.Tests
{
    public class MoodyBluesObjectHooksSettingTests
    {
        private const string D = MoodyBluesObjectHooksSetting.Define;

        [Test]
        public void Disabling_AppendsTheDefine_AndKeepsTheOthersInOrder()
        {
            Assert.AreEqual(new[] { "B", "A", "C", D }, MoodyBluesObjectHooksSetting.WithHooks(new[] { "B", "A", "C" }, false));
        }

        [Test]
        public void Disabling_OnNoDefines_YieldsOnlyTheDefine()
        {
            Assert.AreEqual(new[] { D }, MoodyBluesObjectHooksSetting.WithHooks(new string[0], false));
        }

        [Test]
        public void Disabling_WhenPresent_KeepsItsPlace_AndDropsDuplicates()
        {
            Assert.AreEqual(new[] { "A", D, "B" }, MoodyBluesObjectHooksSetting.WithHooks(new[] { "A", D, "B", D }, false));
        }

        [Test]
        public void Enabling_RemovesTheDefine_AndKeepsTheOthersInOrder()
        {
            Assert.AreEqual(new[] { "B", "A" }, MoodyBluesObjectHooksSetting.WithHooks(new[] { "B", D, "A", D }, true));
        }

        [Test]
        public void Enabling_WhenAbsent_ChangesNothing()
        {
            Assert.AreEqual(new[] { "B", "A" }, MoodyBluesObjectHooksSetting.WithHooks(new[] { "B", "A" }, true));
        }

        [Test]
        public void WithHooks_DoesNotModifyItsInput()
        {
            string[] input = { "A", D };
            MoodyBluesObjectHooksSetting.WithHooks(input, true);
            Assert.AreEqual(new[] { "A", D }, input);
        }
    }
}
