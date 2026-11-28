using AwesomeAssertions;
using CanKit.Pro.CANopen.Cia401;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia401;

/// <summary>Descriptor identity for the CiA 401 profile.</summary>
public class Cia401ProjectTests
{
    [Fact]
    public void The_Descriptor_Answers_To_Profile_401()
    {
        var profile = new Cia401Profile();

        profile.ProfileNumber.Should().Be(401);
        profile.Name.Should().Be("CiA 401");
    }

}
