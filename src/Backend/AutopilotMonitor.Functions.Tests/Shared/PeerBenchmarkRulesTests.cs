#nullable enable
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Services;
using Xunit;

namespace AutopilotMonitor.Functions.Tests.Shared;

/// <summary>
/// Group, window and minimum of the peer benchmark, from sample sessions as the agent registers
/// them (manufacturer and model as Win32_ComputerSystem reports them).
/// </summary>
public class PeerBenchmarkRulesTests
{
    private static SessionSummary Session(
        string manufacturer = "LENOVO", string model = "20XW00JEMZ", bool hybrid = false, bool preProvisioned = false,
        bool selfDeploying = false, string enrollmentType = "v1", bool cloudPc = false) => new()
    {
        Manufacturer = manufacturer,
        Model = model,
        IsHybridJoin = hybrid,
        IsPreProvisioned = preProvisioned,
        IsSelfDeployingProfile = selfDeploying,
        EnrollmentType = enrollmentType,
        IsCloudPc = cloudPc,
    };

    [Fact]
    public void User_driven_splits_by_join_type()
    {
        Assert.Equal(PeerBenchmarkGroups.UserDriven, PeerBenchmarkRules.GroupOf(Session()));
        Assert.Equal(PeerBenchmarkGroups.UserDrivenHybrid, PeerBenchmarkRules.GroupOf(Session(hybrid: true)));
    }

    [Fact]
    public void Pre_provisioning_splits_by_join_type()
    {
        Assert.Equal(PeerBenchmarkGroups.PreProvisioning, PeerBenchmarkRules.GroupOf(Session("Dell Inc.", "Latitude 7430", preProvisioned: true)));
        Assert.Equal(PeerBenchmarkGroups.PreProvisioningHybrid, PeerBenchmarkRules.GroupOf(Session("HP", "EliteBook 840 G9", hybrid: true, preProvisioned: true)));
    }

    [Fact]
    public void Self_deploying_and_device_preparation_ignore_the_join_type()
    {
        Assert.Equal(PeerBenchmarkGroups.SelfDeploying, PeerBenchmarkRules.GroupOf(Session(selfDeploying: true)));
        Assert.Equal(PeerBenchmarkGroups.SelfDeploying, PeerBenchmarkRules.GroupOf(Session(selfDeploying: true, hybrid: true)));
        Assert.Equal(PeerBenchmarkGroups.DevicePreparation, PeerBenchmarkRules.GroupOf(Session(enrollmentType: "v2")));
        Assert.Equal(PeerBenchmarkGroups.DevicePreparation, PeerBenchmarkRules.GroupOf(Session(enrollmentType: "v2", hybrid: true)));
    }

    [Fact]
    public void Class_precedence_decides_before_the_join_type()
    {
        // Pre-provisioning wins over device preparation and self-deploying, as in the fleet aggregates.
        Assert.Equal(PeerBenchmarkGroups.PreProvisioningHybrid,
            PeerBenchmarkRules.GroupOf(Session(preProvisioned: true, enrollmentType: "v2", selfDeploying: true, hybrid: true)));
    }

    [Fact]
    public void A_cloud_pc_is_its_own_group_although_it_reports_the_hyper_v_model()
    {
        var cloudPc = Session("Microsoft Corporation", "Virtual Machine", cloudPc: true);
        Assert.True(VirtualMachineDetection.IsVirtualMachine(cloudPc.Manufacturer, cloudPc.Model));
        Assert.Equal(PeerBenchmarkGroups.CloudPc, PeerBenchmarkRules.GroupOf(cloudPc));
        Assert.Equal(PeerBenchmarkGroups.CloudPc, PeerBenchmarkRules.GroupOf(Session("Microsoft Corporation", "Cloud PC Enterprise 2vCPU/8GB/128GB", cloudPc: true, hybrid: true)));
    }

    [Theory]
    [InlineData("Microsoft Corporation", "Virtual Machine")]
    [InlineData("VMware, Inc.", "VMware20,1")]
    [InlineData("innotek GmbH", "VirtualBox")]
    public void A_virtual_machine_belongs_to_no_group(string manufacturer, string model)
    {
        Assert.Null(PeerBenchmarkRules.GroupOf(Session(manufacturer, model)));
        Assert.Null(PeerBenchmarkRules.GroupOf(Session(manufacturer, model, preProvisioned: true)));
    }

    [Theory]
    [InlineData("Microsoft Corporation", "Virtual Machine")]
    [InlineData("VMware, Inc.", "VMware20,1")]
    public void A_view_only_organization_counts_a_virtual_machine_in_its_class(string manufacturer, string model)
    {
        Assert.Equal(PeerBenchmarkGroups.UserDriven, PeerBenchmarkRules.GroupOf(Session(manufacturer, model), viewOnly: true));
        Assert.Equal(PeerBenchmarkGroups.PreProvisioningHybrid,
            PeerBenchmarkRules.GroupOf(Session(manufacturer, model, hybrid: true, preProvisioned: true), viewOnly: true));
    }

    [Fact]
    public void A_cloud_pc_stays_its_own_group_for_a_view_only_organization()
    {
        Assert.Equal(PeerBenchmarkGroups.CloudPc,
            PeerBenchmarkRules.GroupOf(Session("Microsoft Corporation", "Virtual Machine", cloudPc: true), viewOnly: true));
    }

    [Fact]
    public void A_surface_is_physical_hardware()
    {
        Assert.Equal(PeerBenchmarkGroups.UserDriven, PeerBenchmarkRules.GroupOf(Session("Microsoft Corporation", "Surface Laptop 5")));
    }

    [Theory]
    [InlineData(PeerBenchmarkGroups.UserDriven, 30, 20)]
    [InlineData(PeerBenchmarkGroups.PreProvisioning, 30, 20)]
    [InlineData(PeerBenchmarkGroups.UserDrivenHybrid, 60, 10)]
    [InlineData(PeerBenchmarkGroups.PreProvisioningHybrid, 60, 10)]
    [InlineData(PeerBenchmarkGroups.SelfDeploying, 60, 10)]
    [InlineData(PeerBenchmarkGroups.DevicePreparation, 60, 10)]
    [InlineData(PeerBenchmarkGroups.CloudPc, 60, 10)]
    public void Window_and_minimum_are_fixed_per_group(string group, int windowDays, int minEnrollments)
    {
        Assert.Equal(windowDays, PeerBenchmarkRules.WindowDaysOf(group));
        Assert.Equal(minEnrollments, PeerBenchmarkRules.MinEnrollmentsOf(group));
    }

    [Fact]
    public void A_view_only_organization_uses_sixty_days_and_ten_enrollments_in_every_group()
    {
        foreach (var group in PeerBenchmarkGroups.All)
        {
            Assert.Equal(PeerBenchmarkRules.LongWindowDays, PeerBenchmarkRules.WindowDaysOf(group, viewOnly: true));
            Assert.Equal(10, PeerBenchmarkRules.MinEnrollmentsOf(group, viewOnly: true));
        }
    }

    [Fact]
    public void Every_group_has_a_window_within_the_longest_one()
    {
        foreach (var group in PeerBenchmarkGroups.All)
            Assert.InRange(PeerBenchmarkRules.WindowDaysOf(group), 1, PeerBenchmarkRules.LongWindowDays);
    }
}
