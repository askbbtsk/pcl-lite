using System.Linq;
using FluentValidation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.Validate;

namespace PCL.Core.Test;

[TestClass]
public class ReusableValidatorTests
{
    [TestMethod]
    public void RepeatedInvalidInputDoesNotMultiplyErrors()
    {
        (IValidator<string> Validator, string Input)[] cases =
        [
            (new IntValidator(131072, 512), "100"),
            (new RegexValidator("^abc$"), "xyz"),
            (new StringLengthValidator(3, 10), "a"),
            (new HttpValidator(), "invalid"),
            (new HttpAndUncValidator(), "invalid"),
            (new FileNameValidator(), "name."),
            (new FolderNameValidator(), "name."),
            (new FolderPathValidator(), ""),
            (new BlacklistValidator(["bad"]), "bad")
        ];
        foreach (var (validator, input) in cases)
        {
            var first = validator.Validate(input).Errors.Select(e => e.ErrorMessage).ToArray();
            Assert.IsNotEmpty(first, validator.GetType().Name);
            for (var i = 0; i < 100; i++)
                CollectionAssert.AreEqual(first, validator.Validate(input).Errors.Select(e => e.ErrorMessage).ToArray(),
                    validator.GetType().Name);
        }
    }

    [TestMethod]
    public void OnlyOptionalMemoryAllowsInheritanceAndLimitsRemainLive()
    {
        var memory = new IntValidator { Min = 512, Max = 131072 };
        Assert.IsFalse(memory.Validate("").IsValid);
        memory.AllowEmpty = true;
        Assert.IsTrue(memory.Validate("").IsValid);
        Assert.IsTrue(memory.Validate("512").IsValid);
        Assert.IsTrue(memory.Validate("131072").IsValid);
        Assert.IsFalse(memory.Validate("131073").IsValid);
        Assert.IsFalse(memory.Validate("0").IsValid);
        Assert.IsFalse(memory.Validate("bad").IsValid);
        memory.Min = 1024;
        StringAssert.Contains(memory.Validate("512").Errors.Single().ErrorMessage, "1024");
    }
}
