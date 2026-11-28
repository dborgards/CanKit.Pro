using System;
using AwesomeAssertions;
using CanKit.Pro.CANopen.Cia408;
using Xunit;

namespace CanKit.Pro.Tests.TestCases.CANopen.Cia408;

/// <summary>Descriptor identity for the CiA 408 profile.</summary>
public class Cia408ProjectTests
{
    [Fact]
    public void The_Descriptor_Answers_To_Profile_408()
    {
        var profile = new Cia408Profile();

        profile.ProfileNumber.Should().Be(408);
        profile.Name.Should().Be("CiA 408");
    }

}
