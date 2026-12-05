// SPDX-License-Identifier: AGPL-3.0-only

use super::*;

#[tokio::test]
async fn crests_parcels_web_shop_and_unstuck_persist_and_roundtrip() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("test.db");
    let db = empty_inventory_fixture(&path);
    let parcel_id = db
        .lock()
        .create_parcel(1, "GM", "Welcome", "Starter gift", 500, 777, 2)
        .unwrap();

    let (address, server) = host_test_world(db, Arc::default(), None, 1).await;
    let mut client = TestClient::connect(address, "first", 1).await;

    // 1. Glyphs / Crests: apply, replace list, disapply all.
    client
        .send(C_CREST_APPLY {
            Id: 25001,
            Enable: true,
        })
        .await;
    let applied = client.receive::<S_CREST_APPLY>().await;
    assert_eq!((applied.Id, applied.Enable), (25001, true));
    let info = client.receive::<S_CREST_INFO>().await;
    assert_eq!(info.Crests.len(), 1);
    assert_eq!(info.Crests[0].Id, 25001);

    client
        .send(C_CREST_APPLY_LIST {
            Glyphs: vec![CrestApplyEntry { Id: 25002 }, CrestApplyEntry { Id: 25003 }],
            UseResetItem: false,
        })
        .await;
    let replaced = client.receive::<S_CREST_INFO>().await;
    assert_eq!(
        replaced.Crests.iter().map(|c| c.Id).collect::<Vec<_>>(),
        [25002, 25003]
    );

    // 2. Native Mail / Parcel UI: list, open, claim money + item, delete.
    client.send(C_LIST_PARCEL::default()).await;
    let list = client.receive::<S_LIST_PARCEL>().await;
    assert_eq!(list.TotalCount, 1);
    assert_eq!(
        (list.Messages[0].Id, list.Messages[0].Money),
        (parcel_id, 500)
    );

    client.send(C_SHOW_PARCEL_MESSAGE { Id: parcel_id }).await;
    let msg = client.receive::<S_SHOW_PARCEL_MESSAGE>().await;
    assert_eq!(
        (msg.Id, msg.Title.as_str(), msg.Items[0].Id),
        (parcel_id, "Welcome", 777)
    );

    client
        .send(C_RECV_PARCEL {
            Id: parcel_id,
            ..Default::default()
        })
        .await;
    let recvd = client.receive::<S_RECV_PARCEL>().await;
    assert!(recvd.Success && recvd.Id == parcel_id);
    client.expect(opcode::S_INVEN_USERDATA).await;
    let bag = client.receive::<S_ITEMLIST>().await;
    assert_eq!((bag.Items[0].Id, bag.Items[0].Amount), (777, 2));
    client.expect(opcode::S_ITEMLIST).await;
    client.expect(opcode::S_USER_ITEMLEVEL_INFO).await;

    client
        .send(C_DELETE_PARCEL {
            Ids: vec![ParcelIdEntry { Id: parcel_id }],
        })
        .await;
    let deleted = client.receive::<S_DELETE_PARCEL>().await;
    assert_eq!(deleted.Ids.len(), 1);
    assert_eq!(deleted.Ids[0].Id, parcel_id);

    // 3. Web shop link + Unstuck.
    client
        .write(frame(opcode::C_SHOW_AWESOMIUMWEB_SHOP, &[]).unwrap())
        .await;
    let shop = client.receive::<S_SHOW_AWESOMIUMWEB_SHOP>().await;
    assert!(shop.Link.contains("/shop?player=Alice"));

    client.send(C_TELEPORT_TO_VILLAGE::default()).await;
    let topo = client.receive::<S_LOAD_TOPO>().await;
    assert_eq!(topo.Zone, 5);

    drop(client);
    server.await.unwrap();

    let store = Store::open(&path).unwrap();
    assert_eq!(store.active_crests(1).unwrap(), [25002, 25003]);
    assert!(store.list_parcels(1).unwrap().is_empty());
    assert_eq!(store.money(1).unwrap(), 100_500);
}
