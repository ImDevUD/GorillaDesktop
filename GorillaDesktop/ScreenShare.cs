using System.Collections.Generic;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using UnityEngine;

namespace GorillaDesktop
{
    // Lobide "kim ekranını paylaşıyor ve ekranı nerede" bilgisi. Her oyuncu kendi Photon oyuncu
    // özelliklerine yazar (küçük veri, sadece değişince). Görüntü ve ses GT sunucularından değil,
    // ayrı aktarma sunucusundan gider.
    internal static class ScreenShare
    {
        private const string ShareKey = "gdShare", PoseKey = "gdPose";
        private static float[] lastSentPose;
        private static bool lastSentShare;
        private static float nextSync;

        public static bool InRoom => PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null;

        // Sadece özel odalar (listede görünmeyen, kodla girilen) ve Utilla modlu lobiler
        public static bool InAllowedRoom
        {
            get
            {
                if (!InRoom) return false;
                var room = PhotonNetwork.CurrentRoom;
                if (!room.IsVisible) return true;
                var props = room.CustomProperties;
                return props != null && props.TryGetValue("gameMode", out var mode) && mode != null &&
                       mode.ToString().ToUpperInvariant().Contains("MODDED");
            }
        }

        public static string RoomName => PhotonNetwork.CurrentRoom?.Name ?? "";

        public static string UserIdOf(Player p) => string.IsNullOrEmpty(p.UserId) ? "a" + p.ActorNumber : p.UserId;
        public static string MyUserId => PhotonNetwork.LocalPlayer != null ? UserIdOf(PhotonNetwork.LocalPlayer) : "";

        // Paylaşıyorsam ekranımın yerini (değiştikçe, en fazla saniyede ~3 kez) bildir; paylaşmıyorsam bir kez kapat
        public static void Publish(bool sharing, Transform screen, float width, float aspect)
        {
            if (!InRoom || PhotonNetwork.LocalPlayer == null) { lastSentPose = null; lastSentShare = false; return; }
            if (!sharing)
            {
                if (!lastSentShare) return;
                lastSentShare = false;
                lastSentPose = null;
                PhotonNetwork.LocalPlayer.SetCustomProperties(new Hashtable { { ShareKey, false } });
                return;
            }

            if (Time.time < nextSync) return;
            nextSync = Time.time + 0.3f;
            var p = screen.position;
            var r = screen.rotation;
            var pose = new[] { p.x, p.y, p.z, r.x, r.y, r.z, r.w, width, aspect };
            if (lastSentShare && lastSentPose != null && Same(pose, lastSentPose)) return;
            lastSentShare = true;
            lastSentPose = pose;
            PhotonNetwork.LocalPlayer.SetCustomProperties(new Hashtable { { ShareKey, true }, { PoseKey, pose } });
        }

        // Lobiden çıkınca bir sonraki odada yeniden gönderilsin
        public static void ResetSent()
        {
            lastSentPose = null;
            lastSentShare = false;
        }

        public struct Sharer
        {
            public Player Player;
            public Vector3 Position;
            public Quaternion Rotation;
            public float Width, Aspect;
        }

        // Ekranını paylaşan diğer oyuncular
        public static void GetSharers(List<Sharer> result)
        {
            result.Clear();
            if (!InRoom) return;
            foreach (var p in PhotonNetwork.PlayerListOthers)
            {
                var props = p.CustomProperties;
                if (props == null || !props.TryGetValue(ShareKey, out var on) || !(on is bool b) || !b) continue;
                if (!props.TryGetValue(PoseKey, out var value) || !(value is float[] pose) || pose.Length < 9) continue;
                var rot = new Quaternion(pose[3], pose[4], pose[5], pose[6]);
                if (float.IsNaN(rot.w) || rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w < 0.5f) continue;
                result.Add(new Sharer
                {
                    Player = p,
                    Position = new Vector3(pose[0], pose[1], pose[2]),
                    Rotation = rot.normalized,
                    Width = Mathf.Clamp(pose[7], 0.3f, 6f),
                    Aspect = Mathf.Clamp(pose[8], 0.2f, 2f),
                });
            }
        }

        private static bool Same(float[] a, float[] b)
        {
            for (var i = 0; i < a.Length; i++)
                if (Mathf.Abs(a[i] - b[i]) > 0.005f) return false;
            return true;
        }
    }
}
