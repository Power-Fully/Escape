// 轻量标记：挂在服务器和客户端的尸体箱 GameObject 上，用于区分不同 AI 的尸体容器
// 仅保存 aiId，不含其它逻辑；便于补偿/去重/扫描
using UnityEngine;

namespace EscapeFromDuckovCoopMod
{
    public class CorpseTag : MonoBehaviour
    {
        public int AiId;
    }
}