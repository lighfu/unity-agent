using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
public class AvatarTrackingRig : UdonSharpBehaviour
{
    public Camera bodyCamera;
    public Camera faceCamera;
    public Transform screen;

    private int targetId = -1;
    private Material monitor;

    private void Start()
    {
        var renderer = screen.GetComponent<MeshRenderer>();
        monitor = renderer.material;
        renderer.enabled = true;
    }

    public override void PostLateUpdate()
    {
        var viewer = Networking.LocalPlayer;
        if (!Utilities.IsValid(viewer) || !Utilities.IsValid(monitor)) return;
        var player = Networking.GetOwner(gameObject);
        if (!Utilities.IsValid(player)) return;
        if (targetId != player.playerId)
        {
            targetId = player.playerId;
            // Player (9) contains remote avatars. MirrorReflection (18) is local.
            int mask = player.isLocal ? (1 << 18) : (1 << 9);
            bodyCamera.cullingMask = mask;
            faceCamera.cullingMask = mask;
            monitor.SetFloat("_Remote", player.isLocal ? 0f : 1f);
            Debug.Log("[UnityAgentCamera] viewer=" + viewer.playerId + " target=" + targetId);
        }
        var view = viewer.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
        screen.SetPositionAndRotation(view.position + view.rotation * Vector3.forward, view.rotation);

        var root = player.GetPosition();
        var head = player.GetBonePosition(HumanBodyBones.Head);
        float eye = Mathf.Max(player.GetAvatarEyeHeightAsMeters(), 0.1f);
        if ((head - root).sqrMagnitude < 0.00001f || head == Vector3.zero)
            head = root + Vector3.up * eye;
        var forward = player.GetRotation() * Vector3.forward;
        var center = Vector3.Lerp(root, head, 0.5f);
        float height = Mathf.Max(eye, head.y - root.y);
        center.y = root.y + height * 0.56f;
        Frame(bodyCamera, center, forward, height * 0.72f);
        Frame(faceCamera, head + Vector3.up * eye * 0.025f, forward, eye * 0.205f);
    }

    private void Frame(Camera lens, Vector3 center, Vector3 forward, float size)
    {
        float distance = Mathf.Max(0.3f, size * 4f);
        lens.transform.SetPositionAndRotation(center + forward * distance, Quaternion.LookRotation(-forward, Vector3.up));
        lens.orthographicSize = size;
        lens.farClipPlane = distance * 2f;
    }
}
