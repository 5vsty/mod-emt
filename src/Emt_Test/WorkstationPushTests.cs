using FSDEV.MOD.Emt.Emt.Workstations;
using Newtonsoft.Json.Linq;
using Constants = FSDEV.MOD.Emt.Emt.Constants;
using Env = FSDEV.MOD.Emt.Emt_Test.WorkstationTestEnvironment;
using Requests = FSDEV.MOD.Emt.Emt.Workstations.WorkstationConstants.Requests;

namespace FSDEV.MOD.Emt.Emt_Test;

[TestClass]
public class WorkstationPushTests
{
    /// <summary>Subscribes a websocket of the user through funcGetWorkstationSnapshot and returns its id.</summary>
    private static Guid Subscribe(Env env, Guid userId)
    {
        var websocket = Guid.NewGuid();
        var response = env.SendSingle(userId, Env.Request(Requests.GET_SNAPSHOT, "s"), websocket);
        Assert.IsTrue(response["Successful"]!.Value<bool>(), response.ToString());
        return websocket;
    }

    private static List<JObject> PushesTo(Env env, Guid websocket) =>
        env.Sender.Sent.Where(sent => sent.WebsocketId == websocket).Select(sent => (JObject)sent.Message.Single()).ToList();

    [TestMethod]
    public void UT_PUSH_01_Only_subscribers_that_still_have_Read_get_the_change()
    {
        var env = new Env();
        var created = env.Create("WS-PICK-01", position: Env.Hall1Eg);
        var view1 = Subscribe(env, Env.View1);
        var mgr2 = Subscribe(env, Env.Mgr2);
        var op1 = Guid.NewGuid();
        _ = env.Send(Env.Op1, Env.Request(Requests.GET_SNAPSHOT, "s"), op1);

        var updated = env.Service.Update(Env.Mgr1, "u1", created.Id, 1, new WorkstationInput { Active = false });
        Assert.IsTrue(updated.Successful);

        CollectionAssert.AreEquivalent(new[] { view1, mgr2 }, env.Sender.Sent.Select(sent => sent.WebsocketId).ToArray(), "op1 only has an EMT permission and gets nothing");
        var push = PushesTo(env, view1).Single();
        Assert.AreEqual(Constants.Frontend.EMT_GUID, push["ID"]!.Value<string>());
        Assert.AreEqual(created.Id.ToString(), push[WorkstationConstants.Push.CHANGED]!.Value<string>());
        Assert.AreEqual("Updated", push["ChangeType"]!.Value<string>());
        Assert.IsFalse(push["Workstation"]!["Active"]!.Value<bool>());
        Assert.AreEqual("WS-PICK-01", push["Workstation"]!["Code"]!.Value<string>());
        Assert.IsNotNull(push["Workstation"]!["Name"], "the summary carries the name (column of the table)");
        Assert.IsNull(push["Workstation"]!["HallLabel"], "no hall / floor any more");
        Assert.IsNull(push["Workstation"]!["FloorLabel"], "no hall / floor any more");
        Assert.AreEqual(2L, push["Workstation"]!["Version"]!.Value<long>());
        Assert.IsNull(push["Workstation"]!["Description"], "the push carries the summary only");
    }

    [TestMethod]
    public void UT_PUSH_01_The_snapshot_carries_all_workstations_and_no_layer_choice()
    {
        var env = new Env();
        env.Create("WS-PICK-02");
        env.Create("WS-PICK-01", position: Env.Hall2Og);

        var response = env.SendSingle(Env.View1, Env.Request(Requests.GET_SNAPSHOT, "req-1"));

        Assert.AreEqual("req-1", response[WorkstationConstants.Responses.GET_SNAPSHOT]!.Value<string>());
        CollectionAssert.AreEquivalent(new[] { "ID", WorkstationConstants.Responses.GET_SNAPSHOT, "Successful", "Workstations" }, response.Properties().Select(property => property.Name).ToArray(), "no layer choice any more (05 ADR-017)");
        var workstations = (JArray)response["Workstations"]!;
        CollectionAssert.AreEqual(new[] { "WS-PICK-01", "WS-PICK-02" }, workstations.Select(w => w["Code"]!.Value<string>()).ToArray(), "ordered by code");
        Assert.AreEqual("Halle102", workstations[0]["Position"]!["Hall"]!.Value<string>());
        Assert.IsNull(workstations[0]["HallLabel"], "no hall / floor any more");
        Assert.AreEqual(JTokenType.Null, workstations[1]["Position"]!.Type);
    }

    [TestMethod]
    public void UT_PUSH_02_Create_and_delete_are_pushed_and_a_deleted_workstation_has_no_data()
    {
        var env = new Env();
        var view1 = Subscribe(env, Env.View1);

        var created = env.Create("WS-PICK-09", position: Env.Hall1Eg);
        Assert.IsTrue(env.Service.Delete(Env.Mgr1, created.Id).Successful);

        var pushes = PushesTo(env, view1);
        Assert.AreEqual(2, pushes.Count);
        Assert.AreEqual("Created", pushes[0]["ChangeType"]!.Value<string>());
        Assert.AreEqual("WS-PICK-09", pushes[0]["Workstation"]!["Code"]!.Value<string>());
        Assert.AreEqual("Deleted", pushes[1]["ChangeType"]!.Value<string>());
        Assert.AreEqual(created.Id.ToString(), pushes[1][WorkstationConstants.Push.CHANGED]!.Value<string>());
        Assert.AreEqual(JTokenType.Null, pushes[1]["Workstation"]!.Type);
    }

    [TestMethod]
    public void UT_PUSH_03_Closed_websockets_are_forgotten()
    {
        var env = new Env();
        var view1 = Subscribe(env, Env.View1);
        var mgr2 = Subscribe(env, Env.Mgr2);
        env.Subscribers.Remove(mgr2);
        env.Sender.Closed.Add(view1);

        env.Create("WS-PICK-01");

        Assert.AreEqual(0, env.Sender.Sent.Count);
        Assert.AreEqual(0, env.Subscribers.Count, "a websocket that cannot be reached is no longer subscribed");
    }

    [TestMethod]
    public void UT_PUSH_04_A_forbidden_snapshot_does_not_subscribe()
    {
        var env = new Env();
        var websocket = Guid.NewGuid();

        var response = env.SendSingle(Env.Ne1, Env.Request(Requests.GET_SNAPSHOT, "s"), websocket);

        Assert.IsFalse(response["Successful"]!.Value<bool>());
        Assert.IsFalse(env.Subscribers.Contains(websocket));
    }
}
