#include "StudioX_System.h"

int main(void)
{
    /* 在此创建需要的应用任务。 */
    vTaskStartScheduler();

    /* 仅在调度器启动失败时返回。 */
    configASSERT(0);
    while (1)
    {
    }
}
